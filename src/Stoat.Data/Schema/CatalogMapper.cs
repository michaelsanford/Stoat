using System.Text;
using Stoat.Core.Schema;

namespace Stoat.Data.Schema;

/// <summary>A row of <see cref="CatalogQueries.Schemas"/>.</summary>
internal sealed record SchemaRow(string Name, bool HasUsage, int TableCount);

/// <summary>A row of <see cref="CatalogQueries.AllRelations"/>; <see cref="Table"/> is null for a schema with no relations.</summary>
internal sealed record RelationRow(string Schema, bool HasUsage, string? Table, string? Kind, double? RowEstimate);

/// <summary>A row of <see cref="CatalogQueries.Columns"/>.</summary>
internal sealed record ColumnRow(string Table, string Column, int Ordinal, string DataType, bool NotNull);

/// <summary>
/// A row of <see cref="CatalogQueries.Indexes"/>: one column (key or INCLUDE) of one index. <c>ColumnName</c> is the
/// table column, or null when the key is an expression; <c>ColumnText</c> is the key as the server writes it (quoted
/// column or expression), or null when unavailable. Positions up to <c>KeyCount</c> are key columns.
/// </summary>
internal sealed record IndexColumnRow(
    string Table,
    string Index,
    bool IsUnique,
    bool IsPrimary,
    bool IsValid,
    bool IsPartial,
    string? AccessMethod,
    int KeyCount,
    int Position,
    string? ColumnName,
    string? ColumnText);

/// <summary>A row of <see cref="CatalogQueries.ForeignKeys"/>.</summary>
internal sealed record ForeignKeyRow(string Table, string Constraint, string Column, string TargetSchema, string TargetTable, string TargetColumn);

/// <summary>
/// Turns catalogue rows into the <see cref="Stoat.Core.Schema"/> model. Pure: no I/O, so every rule here is unit
/// tested without a server.
/// </summary>
internal static class CatalogMapper
{
    /// <summary>Shown for an index key that is an expression when the server cannot print it.</summary>
    public const string UnknownExpression = "(expression)";

    /// <summary>Schemas hidden besides those starting <c>pg_</c>: the SQL standard views and DSQL's <c>sys</c> views.</summary>
    public static readonly IReadOnlyList<string> HiddenSchemas = ["information_schema", "sys"];
    internal static readonly string[] HiddenSchemaArray = [.. HiddenSchemas];

    /// <summary>Whether a schema is a system schema the explorer does not show (<c>pg_catalog</c>, <c>pg_toast</c>, <c>sys</c> ...).</summary>
    public static bool IsSystemSchema(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return name.StartsWith("pg_", StringComparison.Ordinal) || HiddenSchemas.Contains(name, StringComparer.Ordinal);
    }

    /// <summary>Maps <c>pg_class.relkind</c> to a kind; null for kinds the explorer does not show (indexes, sequences ...).</summary>
    public static TableKind? Kind(string? relkind) => relkind switch
    {
        "r" or "p" or "f" => TableKind.Table,
        "v" or "m" => TableKind.View,
        _ => null,
    };

    /// <summary>
    /// The planner's estimate as a row count: null for views and when the table has never been analysed
    /// (<c>reltuples</c> is -1 from PostgreSQL 14).
    /// </summary>
    public static long? RowEstimate(TableKind kind, double? reltuples) =>
        kind == TableKind.View || reltuples is not { } r || r < 0 || !double.IsFinite(r)
            ? null
            : r >= 9223372036854775808.0 ? long.MaxValue : (long)Math.Round(r, MidpointRounding.AwayFromZero);

    /// <summary>System schemas removed (defence in depth: the SQL already filters them) and sorted by name.</summary>
    public static IReadOnlyList<SchemaSummary> MapSchemas(IEnumerable<SchemaRow> rows) =>
        [.. rows
            .Where(r => !IsSystemSchema(r.Name))
            .OrderBy(r => r.Name, StringComparer.Ordinal)
            .Select(r => new SchemaSummary(r.Name, r.TableCount, r.HasUsage))];

    /// <summary>Tables and views from relation rows, sorted by schema then name; rows without a shown relation are skipped.</summary>
    /// <param name="rows">Rows of <see cref="CatalogQueries.AllRelations"/> or <see cref="CatalogQueries.SchemaRelations"/>.</param>
    /// <param name="includeWithoutUsage">Whether to list relations of schemas the role has no USAGE on.</param>
    public static IReadOnlyList<TableSummary> MapTables(IEnumerable<RelationRow> rows, bool includeWithoutUsage)
    {
        var tables = new List<TableSummary>();
        foreach (var row in rows)
        {
            if (row.Table is null || Kind(row.Kind) is not { } kind || (!row.HasUsage && !includeWithoutUsage))
            {
                continue;
            }

            tables.Add(new TableSummary(row.Schema, row.Table, kind, RowEstimate(kind, row.RowEstimate)));
        }

        tables.Sort(static (a, b) =>
        {
            var bySchema = string.CompareOrdinal(a.Schema, b.Schema);
            return bySchema != 0 ? bySchema : string.CompareOrdinal(a.Name, b.Name);
        });
        return tables;
    }

    /// <summary>
    /// Checks the relation rows for one requested schema: no rows means it does not exist (3F000) and no USAGE means
    /// its objects cannot be read (42501). Throws <see cref="IntrospectionException"/> in either case.
    /// </summary>
    /// <param name="rows">Rows of <see cref="CatalogQueries.SchemaRelations"/>.</param>
    /// <param name="schema">The schema asked for.</param>
    /// <param name="dbUser">The connection's database role, for the GRANT hint.</param>
    public static void EnsureReadable(IReadOnlyList<RelationRow> rows, string schema, string dbUser)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (rows.Count == 0)
        {
            throw new IntrospectionException("3F000", $"schema \"{schema}\" does not exist", SchemaGoneHint, null);
        }

        if (!rows[0].HasUsage)
        {
            throw new IntrospectionException("42501", $"permission denied for schema {schema}", GrantUsageHint(schema, dbUser), null);
        }
    }

    /// <summary>Shown when a schema in the tree no longer exists.</summary>
    public const string SchemaGoneHint = "The schema may have been dropped or renamed; refresh the explorer.";

    /// <summary>The one-line fix for a role without USAGE on a schema.</summary>
    public static string GrantUsageHint(string schema, string dbUser) =>
        string.IsNullOrEmpty(dbUser)
            ? $"Ask an administrator to grant USAGE: GRANT USAGE ON SCHEMA {SqlIdentifier.Quote(schema)} TO <role>;"
            : $"Ask an administrator to run: GRANT USAGE ON SCHEMA {SqlIdentifier.Quote(schema)} TO {SqlIdentifier.Quote(dbUser)};";

    /// <summary>
    /// Assembles a schema's detail: every relation gets an entry (even with no columns), columns in ordinal order with
    /// PK, UQ and FK flags derived from the index and foreign-key rows, and indexes with the primary key first.
    /// </summary>
    /// <remarks><paramref name="foreignKeys"/> is null when the server has no foreign keys or the query failed; columns then have no FK.</remarks>
    public static SchemaDetail MapSchemaDetail(
        string schema,
        IEnumerable<RelationRow> relations,
        IEnumerable<ColumnRow> columns,
        IEnumerable<IndexColumnRow> indexColumns,
        IEnumerable<ForeignKeyRow>? foreignKeys)
    {
        var tableNames = relations
            .Where(r => r.Table is not null && Kind(r.Kind) is not null)
            .Select(r => r.Table!)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

        var indexesByTable = BuildIndexes(indexColumns)
            .GroupBy(i => i.Table, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        var fkByColumn = new Dictionary<(string Table, string Column), ForeignKeyTarget>();
        foreach (var fk in foreignKeys ?? [])
        {
            // A column in several foreign keys shows the first by constraint name (the query's order).
            fkByColumn.TryAdd((fk.Table, fk.Column), new ForeignKeyTarget(fk.TargetSchema, fk.TargetTable, fk.TargetColumn));
        }

        var columnsByTable = columns
            .GroupBy(c => c.Table, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderBy(c => c.Ordinal).ToList(), StringComparer.Ordinal);

        var tables = new Dictionary<string, TableDetail>(StringComparer.Ordinal);
        foreach (var table in tableNames)
        {
            var indexes = indexesByTable.GetValueOrDefault(table) ?? [];
            var primary = new HashSet<string>(
                indexes.Where(i => i.IsPrimary).SelectMany(i => i.KeyColumnNames.OfType<string>()),
                StringComparer.Ordinal);
            var unique = new HashSet<string>(
                indexes.Where(i => i.IsUnique && !i.IsPrimary && i.IsValid && !i.IsPartial && i.KeyColumnNames.Count == 1)
                    .Select(i => i.KeyColumnNames[0])
                    .OfType<string>(),
                StringComparer.Ordinal);

            var tableColumns = (columnsByTable.GetValueOrDefault(table) ?? [])
                .Select(c => new ColumnInfo(
                    c.Column,
                    c.Ordinal,
                    c.DataType,
                    !c.NotNull,
                    primary.Contains(c.Column),
                    unique.Contains(c.Column),
                    fkByColumn.GetValueOrDefault((table, c.Column))))
                .ToList();

            tables[table] = new TableDetail(tableColumns, [.. indexes.Select(i => i.Info)]);
        }

        return new SchemaDetail(schema, tables);
    }

    /// <summary>
    /// An index as assembled from its rows, with what the column flags need. <c>KeyColumnNames</c> holds, per key
    /// column, the table column name, or null for an expression.
    /// </summary>
    internal sealed record BuiltIndex(string Table, IndexInfo Info, IReadOnlyList<string?> KeyColumnNames, bool IsPrimary, bool IsUnique, bool IsValid, bool IsPartial);

    /// <summary>Groups index-column rows into indexes, per table with the primary key first, then by name.</summary>
    internal static IReadOnlyList<BuiltIndex> BuildIndexes(IEnumerable<IndexColumnRow> rows) =>
        [.. rows
            .GroupBy(r => (r.Table, r.Index))
            .Select(g =>
            {
                var ordered = g.OrderBy(r => r.Position).ToList();
                var first = ordered[0];
                var keys = ordered.Where(r => r.Position <= first.KeyCount).ToList();
                var includes = ordered.Where(r => r.Position > first.KeyCount).ToList();
                var keyTexts = keys.Select(DisplayColumn).ToList();
                var definition = FormatDefinition(first.AccessMethod, keys.Select(SqlColumn), includes.Select(SqlColumn));
                var info = new IndexInfo(first.Index, keyTexts, first.IsUnique, first.IsPrimary, definition, first.IsValid);
                return new BuiltIndex(first.Table, info, [.. keys.Select(k => k.ColumnName)], first.IsPrimary, first.IsUnique, first.IsValid, first.IsPartial);
            })
            .OrderBy(i => i.Table, StringComparer.Ordinal)
            .ThenBy(i => i.IsPrimary ? 0 : 1)
            .ThenBy(i => i.Info.Name, StringComparer.Ordinal)];

    /// <summary>
    /// The short display form of an index: access method then key columns, then any INCLUDE columns, e.g.
    /// <c>btree (customer_id, placed_at)</c> or, on DSQL, <c>btree_index (id) INCLUDE (value)</c>. Without an access
    /// method it is just the column list.
    /// </summary>
    /// <param name="accessMethod">The <c>pg_am.amname</c>, or null when unknown.</param>
    /// <param name="keys">Key columns as SQL text (quoted where needed) or expressions.</param>
    /// <param name="includes">INCLUDE columns as SQL text.</param>
    public static string FormatDefinition(string? accessMethod, IEnumerable<string> keys, IEnumerable<string> includes)
    {
        var builder = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(accessMethod))
        {
            builder.Append(accessMethod).Append(' ');
        }

        builder.Append('(').AppendJoin(", ", keys).Append(')');
        var included = includes.ToList();
        if (included.Count > 0)
        {
            builder.Append(" INCLUDE (").AppendJoin(", ", included).Append(')');
        }

        return builder.ToString();
    }

    // A key for IndexInfo.Columns: the bare column name, or the expression as written.
    private static string DisplayColumn(IndexColumnRow row) =>
        row.ColumnName ?? NonEmpty(row.ColumnText) ?? UnknownExpression;

    // A key for the definition: the column quoted as SQL needs, or the expression as written.
    private static string SqlColumn(IndexColumnRow row) =>
        row.ColumnName is { } name ? SqlIdentifier.Quote(name) : NonEmpty(row.ColumnText) ?? UnknownExpression;

    private static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
