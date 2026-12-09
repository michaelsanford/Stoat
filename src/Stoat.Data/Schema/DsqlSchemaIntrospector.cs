using System.Collections.Concurrent;
using System.Data;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;
using Npgsql;
using Stoat.Core.Auth;
using Stoat.Core.Connections;
using Stoat.Core.Schema;
using Stoat.Data.Connections;

namespace Stoat.Data.Schema;

internal interface ICatalogSessionSource : IAsyncDisposable
{
    ConnectionProfile Connection { get; }

    ValueTask<ICatalogSession> OpenSessionAsync(CancellationToken cancellationToken);
}

internal interface ICatalogSession : IAsyncDisposable
{
    Task<IReadOnlyList<T>> ExecuteAsync<T>(string sql, string? schema, Func<IDataRecord, T> read, CancellationToken cancellationToken);
}

/// <summary>
/// Reads the catalogue of an Aurora DSQL (or PostgreSQL) database with read-only SELECTs over <c>pg_catalog</c>, on
/// its own pooled <see cref="DsqlDataSource"/>. Each call opens a pooled connection, runs one query per result set
/// (never one per table), and returns it to the pool; calls may run concurrently.
/// </summary>
/// <remarks>
/// <para>Parts a server may lack degrade instead of failing: when a query fails with a missing-feature SQLSTATE
/// (<see cref="CatalogErrors.MissingFeatureStates"/>) its simpler fallback runs, and is used from then on for this
/// introspector. Foreign keys are read by a separate query whose failure only leaves them out.</para>
/// <para>Failures surface as <see cref="IntrospectionException"/>, except that a token failure rethrows the original
/// <see cref="AuthException"/> and the caller's cancellation propagates as
/// <see cref="OperationCanceledException"/>.</para>
/// </remarks>
public sealed class DsqlSchemaIntrospector : ISchemaIntrospector
{
    /// <summary>Time allowed for each catalogue query.</summary>
    public static readonly TimeSpan CommandTimeout = DsqlDataSourceFactory.DefaultCommandTimeout;

    private const string AllSchemas = "*";

    private readonly ICatalogSessionSource _source;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<string, bool> _degraded = new(StringComparer.Ordinal);
    private int _disposed;

    internal DsqlSchemaIntrospector(DsqlDataSource dataSource, ILogger logger)
        : this(new NpgsqlCatalogSessionSource(dataSource), logger)
    {
    }

    internal DsqlSchemaIntrospector(ICatalogSessionSource source, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(logger);
        _source = source;
        _logger = logger;
    }

    /// <inheritdoc />
    public ConnectionProfile Connection => _source.Connection;

    private Guid ConnectionId => _source.Connection.Id;

    /// <inheritdoc />
    public Task<IReadOnlyList<SchemaSummary>> ListSchemasAsync(CancellationToken cancellationToken) =>
        RunAsync("list-schemas", null, async db =>
        {
            var stopwatch = Stopwatch.StartNew();
            var rows = await QueryAsync(db, CatalogQueries.Schemas, null, ReadSchema, cancellationToken).ConfigureAwait(false);
            var schemas = CatalogMapper.MapSchemas(rows);
            Log.SchemasListed(_logger, schemas.Count, ConnectionId, stopwatch.ElapsedMilliseconds);
            return schemas;
        }, cancellationToken);

    /// <inheritdoc />
    /// <remarks>
    /// With a schema, it must exist (3F000 otherwise) and the role must have USAGE on it (42501 otherwise). Without one,
    /// schemas the role has no USAGE on are left out.
    /// </remarks>
    public Task<IReadOnlyList<TableSummary>> ListTablesAsync(string? schema, CancellationToken cancellationToken) =>
        RunAsync("list-tables", schema, async db =>
        {
            var stopwatch = Stopwatch.StartNew();
            IReadOnlyList<TableSummary> tables;
            if (schema is null)
            {
                var rows = await QueryAsync(db, CatalogQueries.AllRelations, null, ReadRelation, cancellationToken).ConfigureAwait(false);
                tables = CatalogMapper.MapTables(rows.Where(r => !CatalogMapper.IsSystemSchema(r.Schema)), includeWithoutUsage: false);
            }
            else
            {
                var rows = await ReadSchemaRelationsAsync(db, schema, cancellationToken).ConfigureAwait(false);
                tables = CatalogMapper.MapTables(rows, includeWithoutUsage: true);
            }

            Log.TablesListed(_logger, tables.Count, schema ?? AllSchemas, ConnectionId, stopwatch.ElapsedMilliseconds);
            return tables;
        }, cancellationToken);

    /// <inheritdoc />
    public Task<SchemaDetail> GetSchemaDetailAsync(string schema, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(schema);
        return RunAsync("schema-detail", schema, async db =>
        {
            var stopwatch = Stopwatch.StartNew();
            var relations = await ReadSchemaRelationsAsync(db, schema, cancellationToken).ConfigureAwait(false);
            var columns = await QueryAsync(db, CatalogQueries.Columns, schema, ReadColumn, cancellationToken).ConfigureAwait(false);
            var indexes = await QueryAsync(db, CatalogQueries.Indexes, schema, ReadIndexColumn, cancellationToken).ConfigureAwait(false);
            var foreignKeys = await TryReadForeignKeysAsync(db, schema, cancellationToken).ConfigureAwait(false);

            var detail = CatalogMapper.MapSchemaDetail(schema, relations, columns, indexes, foreignKeys);
            Log.SchemaDetailRead(
                _logger,
                detail.Tables.Count,
                columns.Count,
                detail.Tables.Values.Sum(t => t.Indexes.Count),
                foreignKeys?.Count ?? 0,
                schema,
                ConnectionId,
                stopwatch.ElapsedMilliseconds);
            return detail;
        }, cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            await _source.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task<IReadOnlyList<RelationRow>> ReadSchemaRelationsAsync(ICatalogSession db, string schema, CancellationToken cancellationToken)
    {
        var rows = await QueryAsync(db, CatalogQueries.SchemaRelations, schema, ReadRelation, cancellationToken).ConfigureAwait(false);
        CatalogMapper.EnsureReadable(rows, schema, Connection.DbUser);
        return rows;
    }

    private async Task<IReadOnlyList<ForeignKeyRow>?> TryReadForeignKeysAsync(ICatalogSession db, string schema, CancellationToken cancellationToken)
    {
        try
        {
            return await QueryAsync(db, CatalogQueries.ForeignKeys, schema, ReadForeignKey, cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (CatalogErrors.IsForeignKeyFailureTolerated(ex))
        {
            Log.ForeignKeysUnavailable(_logger, ConnectionId, ex.SqlState);
            return null;
        }
    }

    // Opens a connection, runs the work, and maps failures. Cancellation by the caller propagates as is.
    private async Task<T> RunAsync<T>(string operation, string? schema, Func<ICatalogSession, Task<T>> work, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        try
        {
            var db = await _source.OpenSessionAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                return await work(db).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var mapped = CatalogErrors.Map(ex, Connection, schema);
            var code = mapped switch
            {
                IntrospectionException ie => ie.Code,
                AuthException auth => auth.Code,
                _ => ex.GetType().Name,
            };
            Log.IntrospectionFailed(_logger, operation, ConnectionId, schema ?? AllSchemas, code);

            if (mapped is null || ReferenceEquals(mapped, ex))
            {
                throw;
            }

            if (mapped is AuthException)
            {
                // The original token failure, with its own stack trace.
                ExceptionDispatchInfo.Throw(mapped);
            }

            throw mapped;
        }
    }

    // Runs a catalogue query, switching to its fallback (for good) when the server lacks part of it.
    private async Task<IReadOnlyList<T>> QueryAsync<T>(
        ICatalogSession db,
        CatalogQuery query,
        string? schema,
        Func<IDataRecord, T> read,
        CancellationToken cancellationToken)
    {
        if (query.FallbackSql is { } fallback && _degraded.ContainsKey(query.Name))
        {
            return await db.ExecuteAsync(fallback, schema, read, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            return await db.ExecuteAsync(query.Sql, schema, read, cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (CatalogErrors.ShouldFallBack(ex, query))
        {
            Log.CatalogQueryDegraded(_logger, query.Name, ConnectionId, ex.SqlState);
            _degraded.TryAdd(query.Name, true);
            return await db.ExecuteAsync(query.FallbackSql!, schema, read, cancellationToken).ConfigureAwait(false);
        }
    }

    private static SchemaRow ReadSchema(IDataRecord r) =>
        new(r.GetString(0), r.GetBoolean(1), r.GetInt32(2));

    private static RelationRow ReadRelation(IDataRecord r) =>
        new(r.GetString(0), r.GetBoolean(1), NullableString(r, 2), NullableString(r, 3), r.IsDBNull(4) ? null : r.GetDouble(4));

    private static ColumnRow ReadColumn(IDataRecord r) =>
        new(r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetString(3), r.GetBoolean(4));

    private static IndexColumnRow ReadIndexColumn(IDataRecord r) =>
        new(
            r.GetString(0),
            r.GetString(1),
            r.GetBoolean(2),
            r.GetBoolean(3),
            r.GetBoolean(4),
            r.GetBoolean(5),
            NullableString(r, 6),
            r.GetInt32(7),
            r.GetInt32(8),
            NullableString(r, 9),
            NullableString(r, 10));

    private static ForeignKeyRow ReadForeignKey(IDataRecord r) =>
        new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5));

    private static string? NullableString(IDataRecord r, int ordinal) => r.IsDBNull(ordinal) ? null : r.GetString(ordinal);

    private sealed class NpgsqlCatalogSessionSource : ICatalogSessionSource
    {
        private readonly DsqlDataSource _dataSource;

        public NpgsqlCatalogSessionSource(DsqlDataSource dataSource)
        {
            ArgumentNullException.ThrowIfNull(dataSource);
            _dataSource = dataSource;
        }

        public ConnectionProfile Connection => _dataSource.Connection;

        public async ValueTask<ICatalogSession> OpenSessionAsync(CancellationToken cancellationToken)
        {
            var db = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            return new NpgsqlCatalogSession(db);
        }

        public ValueTask DisposeAsync() => _dataSource.DisposeAsync();
    }

    private sealed class NpgsqlCatalogSession(NpgsqlConnection db) : ICatalogSession
    {
        public async Task<IReadOnlyList<T>> ExecuteAsync<T>(string sql, string? schema, Func<IDataRecord, T> read, CancellationToken cancellationToken)
        {
            await using var command = new NpgsqlCommand(sql, db) { CommandTimeout = (int)CommandTimeout.TotalSeconds };
            if (sql.Contains("@hidden", StringComparison.Ordinal))
            {
                command.Parameters.Add(new NpgsqlParameter<string[]>("hidden", CatalogMapper.HiddenSchemaArray));
            }

            if (sql.Contains("@schema", StringComparison.Ordinal))
            {
                command.Parameters.Add(new NpgsqlParameter<string>("schema", schema ?? throw new InvalidOperationException("The query needs a schema.")));
            }

            var results = new List<T>();
            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    results.Add(read(reader));
                }
            }

            return results;
        }

        public ValueTask DisposeAsync() => db.DisposeAsync();
    }
}
