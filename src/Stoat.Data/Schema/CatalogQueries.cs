namespace Stoat.Data.Schema;

/// <summary>
/// A catalogue query and, where part of it may be missing on some servers, a simpler fallback that returns the same
/// columns. <see cref="Name"/> is what the log shows; SQL text is never logged above debug.
/// </summary>
internal sealed record CatalogQuery(string Name, string Sql, string? FallbackSql = null);

/// <summary>
/// The SQL the introspector runs. Every statement is a read-only SELECT over <c>pg_catalog</c>; values are always bound
/// as parameters (markers <c>@schema</c>, <c>@hidden</c>, turned into <c>$1</c>/<c>$2</c> by <see cref="Bind"/>), never
/// concatenated. Aurora DSQL documents <c>pg_namespace</c>,
/// <c>pg_class</c>, <c>pg_attribute</c>, <c>pg_index</c>, <c>pg_constraint</c>, <c>pg_am</c> and <c>pg_type</c> as
/// supported; the fallbacks drop the functions whose support it does not document (<c>has_schema_privilege</c>,
/// <c>format_type</c>, <c>pg_get_indexdef</c>).
/// </summary>
internal static class CatalogQueries
{
    // Relation kinds shown: ordinary, partitioned and foreign tables; views and materialised views.
    private const string RelKinds = "('r','p','f','v','m')";

    // System schemas: everything starting pg_ (pg_catalog, pg_toast, pg_temp_N ...) plus @hidden.
    private const string UserSchemaFilter = "left(n.nspname, 3) <> 'pg_' AND n.nspname <> ALL(@hidden)";

    /// <summary>User schemas with their relation counts and whether the role has USAGE. Columns: name, has_usage, table_count.</summary>
    public static readonly CatalogQuery Schemas = new(
        "schemas",
        SchemasSql("has_schema_privilege(n.oid, 'USAGE')"),
        SchemasSql("true"));

    /// <summary>
    /// Every relation in the user schemas, with one row (null relation columns) for a schema that has none. Columns:
    /// schema_name, has_usage, table_name, kind, row_estimate.
    /// </summary>
    public static readonly CatalogQuery AllRelations = new(
        "relations",
        RelationsSql("has_schema_privilege(n.oid, 'USAGE')", UserSchemaFilter),
        RelationsSql("true", UserSchemaFilter));

    /// <summary>As <see cref="AllRelations"/> for the one schema <c>@schema</c>; no rows means it does not exist.</summary>
    public static readonly CatalogQuery SchemaRelations = new(
        "schema-relations",
        RelationsSql("has_schema_privilege(n.oid, 'USAGE')", "n.nspname = @schema"),
        RelationsSql("true", "n.nspname = @schema"));

    /// <summary>Columns of every table and view in <c>@schema</c>. Columns: table_name, column_name, ordinal, data_type, not_null.</summary>
    public static readonly CatalogQuery Columns = new(
        "columns",
        ColumnsSql("format_type(a.atttypid, a.atttypmod)"),
        ColumnsSql("t.typname::text"));

    /// <summary>
    /// One row per index column (key and INCLUDE) for every index on a table in <c>@schema</c>. Columns: table_name,
    /// index_name, is_unique, is_primary, is_valid, is_partial, access_method, key_count, position, column_name
    /// (null for an expression), column_text (the key as written; null in the fallback).
    /// </summary>
    public static readonly CatalogQuery Indexes = new(
        "indexes",
        IndexesSql("am.amname::text", "pg_get_indexdef(x.indexrelid, k.ord, true)", "LEFT JOIN pg_catalog.pg_am am ON am.oid = i.relam"),
        IndexesSql("NULL::text", "NULL::text", string.Empty));

    /// <summary>
    /// Foreign-key columns of tables in <c>@schema</c> and what they reference. Columns: table_name, constraint_name,
    /// column_name, target_schema, target_table, target_column. Run on its own so a server without foreign keys or
    /// <c>pg_constraint</c> costs only this query.
    /// </summary>
    public static readonly CatalogQuery ForeignKeys = new(
        "foreign-keys",
        """
        SELECT t.relname AS table_name, con.conname AS constraint_name, a.attname AS column_name,
               fn.nspname AS target_schema, ft.relname AS target_table, fa.attname AS target_column
        FROM pg_catalog.pg_constraint con
        JOIN pg_catalog.pg_class t ON t.oid = con.conrelid
        JOIN pg_catalog.pg_namespace n ON n.oid = t.relnamespace
        JOIN pg_catalog.pg_class ft ON ft.oid = con.confrelid
        JOIN pg_catalog.pg_namespace fn ON fn.oid = ft.relnamespace
        CROSS JOIN LATERAL unnest(con.conkey, con.confkey) WITH ORDINALITY AS k(attnum, fattnum, ord)
        JOIN pg_catalog.pg_attribute a ON a.attrelid = con.conrelid AND a.attnum = k.attnum
        JOIN pg_catalog.pg_attribute fa ON fa.attrelid = con.confrelid AND fa.attnum = k.fattnum
        WHERE con.contype = 'f' AND n.nspname = @schema
        ORDER BY t.relname, con.conname, k.ord
        """);

    private static string SchemasSql(string usage) => $"""
        SELECT n.nspname AS name, {usage} AS has_usage, count(c.oid)::int AS table_count
        FROM pg_catalog.pg_namespace n
        LEFT JOIN pg_catalog.pg_class c ON c.relnamespace = n.oid AND c.relkind IN {RelKinds}
        WHERE {UserSchemaFilter}
        GROUP BY n.oid, n.nspname
        ORDER BY n.nspname
        """;

    private static string RelationsSql(string usage, string filter) => $"""
        SELECT n.nspname AS schema_name, {usage} AS has_usage, c.relname AS table_name, c.relkind::text AS kind,
               c.reltuples::float8 AS row_estimate
        FROM pg_catalog.pg_namespace n
        LEFT JOIN pg_catalog.pg_class c ON c.relnamespace = n.oid AND c.relkind IN {RelKinds}
        WHERE {filter}
        ORDER BY n.nspname, c.relname
        """;

    private static string ColumnsSql(string type) => $"""
        SELECT c.relname AS table_name, a.attname AS column_name, a.attnum::int AS ordinal, {type} AS data_type,
               a.attnotnull AS not_null
        FROM pg_catalog.pg_class c
        JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
        JOIN pg_catalog.pg_attribute a ON a.attrelid = c.oid
        JOIN pg_catalog.pg_type t ON t.oid = a.atttypid
        WHERE n.nspname = @schema AND c.relkind IN {RelKinds} AND a.attnum > 0 AND NOT a.attisdropped
        ORDER BY c.relname, a.attnum
        """;

    private static string IndexesSql(string accessMethod, string columnText, string amJoin) => $"""
        SELECT t.relname AS table_name, i.relname AS index_name, x.indisunique AS is_unique,
               x.indisprimary AS is_primary, x.indisvalid AS is_valid, x.indpred IS NOT NULL AS is_partial,
               {accessMethod} AS access_method, x.indnkeyatts::int AS key_count, k.ord AS position,
               a.attname AS column_name, {columnText} AS column_text
        FROM pg_catalog.pg_index x
        JOIN pg_catalog.pg_class t ON t.oid = x.indrelid
        JOIN pg_catalog.pg_namespace n ON n.oid = t.relnamespace
        JOIN pg_catalog.pg_class i ON i.oid = x.indexrelid
        {amJoin}
        CROSS JOIN LATERAL generate_series(1, x.indnatts::int) AS k(ord)
        LEFT JOIN pg_catalog.pg_attribute a ON a.attrelid = x.indrelid AND a.attnum = x.indkey[k.ord - 1] AND x.indkey[k.ord - 1] <> 0
        WHERE n.nspname = @schema
        ORDER BY t.relname, i.relname, k.ord
        """;

    /// <summary>
    /// Replaces the named markers with positional parameters (Npgsql SQL rewriting is off, see
    /// <see cref="NpgsqlSwitches"/>): <c>@hidden</c> first, then <c>@schema</c>, in the order the caller binds them.
    /// </summary>
    public static string Bind(string sql, out bool usesHidden, out bool usesSchema)
    {
        ArgumentNullException.ThrowIfNull(sql);
        usesHidden = sql.Contains("@hidden", StringComparison.Ordinal);
        usesSchema = sql.Contains("@schema", StringComparison.Ordinal);
        var next = 1;
        if (usesHidden)
        {
            sql = sql.Replace("@hidden", "$" + next++.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        }

        if (usesSchema)
        {
            sql = sql.Replace("@schema", "$" + next.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        }

        return sql;
    }
}
