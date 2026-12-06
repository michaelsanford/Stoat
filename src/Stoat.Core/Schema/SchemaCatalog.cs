using Stoat.Core.Connections;

namespace Stoat.Core.Schema;

/// <summary>
/// The cached catalogue of one saved connection: schemas, tables per schema, and columns and indexes per schema, each
/// loaded lazily on first request and kept until <see cref="RefreshAsync"/> or <see cref="Invalidate"/>. Requests for
/// the same item share one round trip. A refresh keeps the old values visible until the new ones arrive. The cache
/// survives switching connections; the <see cref="ISchemaIntrospector"/> that reads it is attached while the connection
/// has a token session.
/// </summary>
/// <remarks>Thread-safe. Background loads raise <see cref="Changed"/> on the thread pool; <see cref="Invalidate"/> raises it on the caller's thread.</remarks>
public sealed class SchemaCatalog : IAsyncDisposable, Sql.ISchemaSnapshot
{
    private const string SchemasKey = "schemas";
    private const string AllTablesKey = "\0all-tables";

    private readonly Lock _gate = new();
    private readonly Dictionary<string, IReadOnlyList<TableSummary>> _tables = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SchemaDetail> _details = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task> _inFlight = new(StringComparer.Ordinal);
    private IReadOnlyList<SchemaSummary>? _schemas;
    private ISchemaIntrospector? _introspector;
    private CancellationTokenSource _lifetime = new();
    private int _generation;
    private bool _disposed;

    public SchemaCatalog(ConnectionProfile connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        Connection = connection;
    }

    /// <summary>The connection whose catalogue this is.</summary>
    public ConnectionProfile Connection { get; }

    /// <summary>Raised after any cached item is loaded, refreshed or dropped. On the thread pool.</summary>
    public event EventHandler? Changed;

    /// <summary>Whether an introspector is attached, so items can be loaded.</summary>
    public bool CanLoad
    {
        get
        {
            lock (_gate)
            {
                return _introspector is not null;
            }
        }
    }

    /// <summary>The cached schemas, or null before the first load.</summary>
    public IReadOnlyList<SchemaSummary>? Schemas
    {
        get
        {
            lock (_gate)
            {
                return _schemas;
            }
        }
    }

    /// <summary>The cached tables of <paramref name="schema"/>, if loaded.</summary>
    public IReadOnlyList<TableSummary>? TablesOf(string schema)
    {
        lock (_gate)
        {
            return _tables.GetValueOrDefault(schema);
        }
    }

    /// <summary>The cached columns and indexes of <paramref name="schema"/>, if loaded.</summary>
    public SchemaDetail? DetailOf(string schema)
    {
        lock (_gate)
        {
            return _details.GetValueOrDefault(schema);
        }
    }

    /// <summary>The cached columns and indexes of one table, if its schema's detail is loaded.</summary>
    public TableDetail? DetailOf(string schema, string table) => DetailOf(schema)?.Tables.GetValueOrDefault(table);

    /// <summary>Whether the item with <paramref name="key"/> (<see cref="TablesKey"/>, <see cref="DetailKey"/>, <see cref="SchemaListKey"/>) is loading now.</summary>
    public bool IsLoading(string key)
    {
        lock (_gate)
        {
            return _inFlight.ContainsKey(key);
        }
    }

    /// <summary>Key for <see cref="IsLoading"/>: the schema list.</summary>
    public static string SchemaListKey => SchemasKey;

    /// <summary>Key for <see cref="IsLoading"/>: one schema's tables.</summary>
    public static string TablesKey(string schema) => "tables:" + schema;

    /// <summary>Key for <see cref="IsLoading"/>: one schema's columns and indexes.</summary>
    public static string DetailKey(string schema) => "detail:" + schema;

    /// <summary>
    /// Attaches the introspector for the connection's current token session, or detaches with null. Loads in progress
    /// on the old one are cancelled; the cache is kept. The catalog owns and disposes introspectors it is given; once
    /// the catalog is disposed (its connection was deleted or retargeted) it disposes them at once.
    /// </summary>
    public void Attach(ISchemaIntrospector? introspector)
    {
        ISchemaIntrospector? old;
        CancellationTokenSource oldLifetime;
        var disposedHit = false;
        lock (_gate)
        {
            if (_disposed)
            {
                disposedHit = true;
                old = introspector;
                oldLifetime = null!;
            }
            else if (ReferenceEquals(introspector, _introspector))
            {
                return;
            }
            else
            {
                old = _introspector;
                oldLifetime = _lifetime;
                _introspector = introspector;
                _lifetime = new CancellationTokenSource();
                _generation++;
                _inFlight.Clear();
            }
        }

        if (disposedHit)
        {
            if (old is not null)
            {
                _ = DisposeQuietlyAsync(old);
            }

            return;
        }

        Retire(old, oldLifetime);
    }

    /// <summary>The schemas, from the cache or loaded now.</summary>
    /// <exception cref="IntrospectionException">Not connected, or the query failed.</exception>
    public Task<IReadOnlyList<SchemaSummary>> GetSchemasAsync(CancellationToken cancellationToken)
    {
        var cached = Schemas;
        return cached is not null
            ? Task.FromResult(cached)
            : LoadAsync(SchemasKey, (i, ct) => i.ListSchemasAsync(ct), r => _schemas = r, cancellationToken);
    }

    /// <summary>The tables of <paramref name="schema"/>, from the cache or loaded now.</summary>
    /// <exception cref="IntrospectionException">Not connected, or the query failed.</exception>
    public Task<IReadOnlyList<TableSummary>> GetTablesAsync(string schema, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(schema);
        return TablesOf(schema) is { } cached
            ? Task.FromResult(cached)
            : LoadAsync(TablesKey(schema), (i, ct) => i.ListTablesAsync(schema, ct), r => _tables[schema] = r, cancellationToken);
    }

    /// <summary>The columns and indexes of every table in <paramref name="schema"/>, from the cache or loaded now.</summary>
    /// <exception cref="IntrospectionException">Not connected, or the query failed.</exception>
    public Task<SchemaDetail> GetSchemaDetailAsync(string schema, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(schema);
        return DetailOf(schema) is { } cached
            ? Task.FromResult(cached)
            : LoadAsync(DetailKey(schema), (i, ct) => i.GetSchemaDetailAsync(schema, ct), r => _details[schema] = r, cancellationToken);
    }

    /// <summary>
    /// Loads the tables of every schema in one round trip (for the filter, which searches the whole catalogue).
    /// Schemas whose tables are already cached are replaced with the fresh list.
    /// </summary>
    /// <exception cref="IntrospectionException">Not connected, or the query failed.</exception>
    public Task LoadAllTablesAsync(CancellationToken cancellationToken) =>
        LoadAsync<IReadOnlyList<TableSummary>>(
            AllTablesKey,
            (i, ct) => i.ListTablesAsync(null, ct),
            all =>
            {
                var present = new HashSet<string>(StringComparer.Ordinal);
                foreach (var group in all.GroupBy(t => t.Schema, StringComparer.Ordinal))
                {
                    _tables[group.Key] = [.. group];
                    present.Add(group.Key);
                }

                // Schemas with no visible tables (including ones whose tables were all dropped) become empty.
                foreach (var s in _schemas ?? [])
                {
                    if (!present.Contains(s.Name))
                    {
                        _tables[s.Name] = [];
                        present.Add(s.Name);
                    }
                }

                foreach (var existing in _tables.Keys.ToArray())
                {
                    if (!present.Contains(existing))
                    {
                        _tables[existing] = [];
                    }
                }
            },
            cancellationToken);

    /// <summary>
    /// Reloads everything cached so far in the background, keeping the old values until each new one arrives. Items
    /// that fail keep their old value; the first failure is rethrown once all have finished.
    /// </summary>
    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        string[] tableSchemas;
        string[] detailSchemas;
        lock (_gate)
        {
            tableSchemas = [.. _tables.Keys];
            detailSchemas = [.. _details.Keys];
        }

        var loads = new List<Task>
        {
            LoadAsync(SchemasKey, (i, ct) => i.ListSchemasAsync(ct), r => _schemas = r, cancellationToken),
        };
        loads.AddRange(tableSchemas.Select(s =>
            LoadAsync(TablesKey(s), (i, ct) => i.ListTablesAsync(s, ct), r => _tables[s] = r, cancellationToken)));
        loads.AddRange(detailSchemas.Select(s =>
            LoadAsync(DetailKey(s), (i, ct) => i.GetSchemaDetailAsync(s, ct), r => _details[s] = r, cancellationToken)));
        await Task.WhenAll(loads).ConfigureAwait(false);
    }

    /// <summary>Drops every cached item, for example when the connection's role changed.</summary>
    public void Invalidate()
    {
        CancellationTokenSource oldLifetime;
        lock (_gate)
        {
            _schemas = null;
            _tables.Clear();
            _details.Clear();
            _inFlight.Clear();
            _generation++;
            oldLifetime = _lifetime;
            _lifetime = new CancellationTokenSource();
        }

        try
        {
            oldLifetime.Cancel();
        }
        finally
        {
            oldLifetime.Dispose();
        }

        RaiseChanged();
    }

    public async ValueTask DisposeAsync()
    {
        ISchemaIntrospector? old;
        CancellationTokenSource lifetime;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            old = _introspector;
            lifetime = _lifetime;
            _introspector = null;
            _inFlight.Clear();
            _generation++;
        }

        try
        {
            lifetime.Cancel();
        }
        finally
        {
            lifetime.Dispose();
        }

        if (old is not null)
        {
            await DisposeQuietlyAsync(old).ConfigureAwait(false);
        }
    }

    private static void Retire(ISchemaIntrospector? introspector, CancellationTokenSource lifetime)
    {
        try
        {
            lifetime.Cancel();
        }
        finally
        {
            lifetime.Dispose();
        }

        if (introspector is not null)
        {
            _ = DisposeQuietlyAsync(introspector);
        }
    }

    private static async Task DisposeQuietlyAsync(ISchemaIntrospector introspector)
    {
        try
        {
            await introspector.DisposeAsync().ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Disposal of a retired introspector must never surface.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    /// <summary>
    /// Runs one load per key at a time on the thread pool under the catalog's lifetime (so a caller giving up does not
    /// cancel it for others), stores the result if the introspector is still the same, and raises <see cref="Changed"/>.
    /// </summary>
    private Task<T> LoadAsync<T>(
        string key,
        Func<ISchemaIntrospector, CancellationToken, Task<T>> load,
        Action<T> store,
        CancellationToken cancellationToken)
    {
        Task<T> task;
        var started = false;
        lock (_gate)
        {
            if (_disposed)
            {
                // Retired (connection deleted or retargeted): callers treat it like a switch of connection.
                return Task.FromCanceled<T>(new CancellationToken(canceled: true));
            }

            if (_inFlight.TryGetValue(key, out var existing) && existing is Task<T> shared)
            {
                task = shared;
            }
            else if (_introspector is not { } introspector)
            {
                return Task.FromException<T>(new IntrospectionException(
                    null, $"Not connected to {Connection.Name}.", "Choose the connection to read its catalogue.", null));
            }
            else
            {
                var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
                task = completion.Task;
                _inFlight[key] = task;
                started = true;
                _ = RunAsync(key, introspector, _generation, load, store, completion, _lifetime.Token);
            }
        }

        if (started)
        {
            RaiseChanged(); // Loading state changed.
        }

        return task.WaitAsync(cancellationToken);
    }

    private async Task RunAsync<T>(
        string key,
        ISchemaIntrospector introspector,
        int generation,
        Func<ISchemaIntrospector, CancellationToken, Task<T>> load,
        Action<T> store,
        TaskCompletionSource<T> completion,
        CancellationToken lifetime)
    {
        T result = default!;
        Exception? failure = null;
        try
        {
            result = await Task.Run(() => load(introspector, lifetime), lifetime).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Handed to every waiter through the completion source.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            failure = ex;
        }

        bool stale;
        lock (_gate)
        {
            stale = _disposed || generation != _generation || !ReferenceEquals(introspector, _introspector);
            if (failure is null && !stale)
            {
                store(result);
            }

            if (_inFlight.TryGetValue(key, out var current) && ReferenceEquals(current, completion.Task))
            {
                _inFlight.Remove(key);
            }
        }

        // Cache and loading state are updated before any waiter resumes.
        if (failure is OperationCanceledException || (failure is null && stale))
        {
            completion.TrySetCanceled(lifetime.IsCancellationRequested ? lifetime : CancellationToken.None);
        }
        else if (failure is not null)
        {
            completion.TrySetException(failure);
        }
        else
        {
            completion.TrySetResult(result);
        }

        RaiseChanged();
    }

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
#pragma warning disable CA1031 // Listener exceptions must never break catalog operations or crash background loads.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }
}
