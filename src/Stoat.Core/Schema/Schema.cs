using Stoat.Core.Auth;
using Stoat.Core.Connections;

namespace Stoat.Core.Schema;

/// <summary>A schema (namespace) in the cluster's database.</summary>
/// <param name="Name">The schema name.</param>
/// <param name="TableCount">Tables and views in the schema the role can see.</param>
/// <param name="HasUsage">Whether the role has USAGE on the schema; without it, its objects cannot be listed.</param>
public sealed record SchemaSummary(string Name, int TableCount, bool HasUsage);

/// <summary>What a relation is.</summary>
public enum TableKind
{
    Table,
    View,
}

/// <summary>A table or view.</summary>
/// <param name="Schema">The schema it is in.</param>
/// <param name="Name">The table name.</param>
/// <param name="Kind">Table or view.</param>
/// <param name="RowEstimate">The planner's row estimate; null when the table has never been analysed or for views.</param>
public sealed record TableSummary(string Schema, string Name, TableKind Kind, long? RowEstimate)
{
    /// <summary>"schema.table", quoted only where SQL needs it.</summary>
    public string QualifiedName => $"{SqlIdentifier.Quote(Schema)}.{SqlIdentifier.Quote(Name)}";
}

/// <summary>Where a foreign key column points.</summary>
public sealed record ForeignKeyTarget(string Schema, string Table, string Column)
{
    public override string ToString() => $"{Schema}.{Table}.{Column}";
}

/// <summary>A column of a table or view.</summary>
/// <param name="Name">The column name.</param>
/// <param name="Ordinal">1-based position in the table.</param>
/// <param name="DataType">The type as PostgreSQL formats it, e.g. <c>numeric(12,2)</c>, <c>timestamptz</c>, <c>uuid</c>.</param>
/// <param name="IsNullable">False when the column is NOT NULL.</param>
/// <param name="IsPrimaryKey">Part of the primary key.</param>
/// <param name="IsUnique">Covered on its own by a unique constraint or unique index (not the primary key).</param>
/// <param name="ForeignKey">The referenced column, when the cluster has foreign keys and this column is one.</param>
public sealed record ColumnInfo(
    string Name,
    int Ordinal,
    string DataType,
    bool IsNullable,
    bool IsPrimaryKey,
    bool IsUnique,
    ForeignKeyTarget? ForeignKey);

/// <summary>An index on a table.</summary>
/// <param name="Name">The index name.</param>
/// <param name="Columns">Key columns in order (expressions as written).</param>
/// <param name="IsUnique">A unique index.</param>
/// <param name="IsPrimary">The primary key's index.</param>
/// <param name="Definition">Short form for display, e.g. <c>btree_index (customer_id, placed_at)</c>.</param>
/// <param name="IsValid">False while an asynchronous build (<c>CREATE INDEX ASYNC</c>) is still running.</param>
public sealed record IndexInfo(string Name, IReadOnlyList<string> Columns, bool IsUnique, bool IsPrimary, string Definition, bool IsValid = true);

/// <summary>Columns and indexes of one table.</summary>
public sealed record TableDetail(IReadOnlyList<ColumnInfo> Columns, IReadOnlyList<IndexInfo> Indexes);

/// <summary>Columns and indexes of every table in a schema, keyed by table name (ordinal).</summary>
public sealed record SchemaDetail(string Schema, IReadOnlyDictionary<string, TableDetail> Tables);

/// <summary>
/// Reads the database catalogue (<c>information_schema</c> and <c>pg_catalog</c>) for one connection. Every call is a
/// network round trip on the thread pool and is cancellable. Implementations must tolerate catalogues where a feature
/// cannot be read (for example foreign keys the role cannot see): that feature is simply absent from the results.
/// </summary>
public interface ISchemaIntrospector : IAsyncDisposable
{
    /// <summary>The connection being read.</summary>
    ConnectionProfile Connection { get; }

    /// <summary>User schemas, excluding <c>pg_catalog</c>, <c>information_schema</c> and other system schemas.</summary>
    /// <exception cref="IntrospectionException">The catalogue query failed.</exception>
    /// <exception cref="AuthException">A token could not be generated.</exception>
    Task<IReadOnlyList<SchemaSummary>> ListSchemasAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Tables and views in <paramref name="schema"/>, or in every user schema the role has USAGE on when it is null;
    /// sorted by schema then name.
    /// </summary>
    /// <exception cref="IntrospectionException">
    /// The catalogue query failed; for a named schema, 3F000 when it does not exist and 42501 without USAGE on it.
    /// </exception>
    /// <exception cref="AuthException">A token could not be generated.</exception>
    Task<IReadOnlyList<TableSummary>> ListTablesAsync(string? schema, CancellationToken cancellationToken);

    /// <summary>Columns and indexes of every table and view in <paramref name="schema"/>.</summary>
    /// <exception cref="IntrospectionException">The catalogue query failed.</exception>
    /// <exception cref="AuthException">A token could not be generated.</exception>
    Task<SchemaDetail> GetSchemaDetailAsync(string schema, CancellationToken cancellationToken);
}

/// <summary>Creates an introspector over a connection's token session.</summary>
public interface ISchemaIntrospectorFactory
{
    /// <summary>The introspector owns its connections (not the session); dispose it when done.</summary>
    ISchemaIntrospector Create(ITokenSession session);
}

/// <summary>A catalogue query failed on the server or the connection.</summary>
public sealed class IntrospectionException : Exception
{
    public IntrospectionException()
        : this(null, "Introspection failed.", null, null)
    {
    }

    public IntrospectionException(string message)
        : this(null, message, null, null)
    {
    }

    public IntrospectionException(string message, Exception innerException)
        : this(null, message, null, innerException)
    {
    }

    /// <summary>Creates an introspection exception with SQLSTATE, message, hint and inner driver exception.</summary>
    /// <param name="sqlState">The five-character SQLSTATE, e.g. <c>42501</c>; null for connection failures.</param>
    /// <param name="message">The server's message, safe to show (never contains credentials).</param>
    /// <param name="hint">The server's hint or Stoat's suggestion, if any.</param>
    /// <param name="innerException">The driver exception.</param>
    public IntrospectionException(string? sqlState, string message, string? hint, Exception? innerException)
        : base(message, innerException)
    {
        SqlState = sqlState;
        Hint = hint;
    }

    /// <summary>The SQLSTATE, e.g. <c>42501</c> (insufficient_privilege); null when not from the server.</summary>
    public string? SqlState { get; }

    /// <summary>A one-line suggestion, if any.</summary>
    public string? Hint { get; }

    /// <summary>Insufficient privilege (SQLSTATE 42501).</summary>
    public bool IsPermissionDenied => SqlState == "42501";

    /// <summary>"42501 insufficient_privilege"-style code for display, or the exception's own name.</summary>
    public string Code => SqlState is { } s ? $"{s} {SqlStates.Name(s)}".TrimEnd() : "IntrospectionFailed";
}

/// <summary>Names of the SQLSTATEs Stoat shows.</summary>
public static class SqlStates
{
    /// <summary>The condition name for a SQLSTATE, or empty when not known.</summary>
    public static string Name(string sqlState) => sqlState switch
    {
        "42501" => "insufficient_privilege",
        "42P01" => "undefined_table",
        "42883" => "undefined_function",
        "0A000" => "feature_not_supported",
        "3F000" => "invalid_schema_name",
        "57014" => "query_canceled",
        "08006" => "connection_failure",
        "53300" => "too_many_connections",
        "40001" => "serialization_failure",
        _ => string.Empty,
    };
}
