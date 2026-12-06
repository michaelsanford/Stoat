using Stoat.Core.Schema;
using Stoat.Data.Schema;

namespace Stoat.Data.Tests.Schema;

public sealed class CatalogMapperTests
{
    [Theory]
    [InlineData("pg_catalog", true)]
    [InlineData("pg_toast", true)]
    [InlineData("pg_temp_3", true)]
    [InlineData("pg_toast_temp_3", true)]
    [InlineData("information_schema", true)]
    [InlineData("sys", true)]
    [InlineData("public", false)]
    [InlineData("sales", false)]
    [InlineData("pgsales", false)]
    [InlineData("Sys", false)]
    [InlineData("system", false)]
    public void SystemSchemas(string name, bool hidden) => Assert.Equal(hidden, CatalogMapper.IsSystemSchema(name));

    [Fact]
    public void HiddenSchemasAreAllSystem() => Assert.All(CatalogMapper.HiddenSchemas, s => Assert.True(CatalogMapper.IsSystemSchema(s)));

    [Theory]
    [InlineData("r", TableKind.Table)]
    [InlineData("p", TableKind.Table)]
    [InlineData("f", TableKind.Table)]
    [InlineData("v", TableKind.View)]
    [InlineData("m", TableKind.View)]
    [InlineData("i", null)]
    [InlineData("S", null)]
    [InlineData(null, null)]
    public void Kinds(string? relkind, TableKind? expected) => Assert.Equal(expected, CatalogMapper.Kind(relkind));

    [Theory]
    [InlineData(TableKind.Table, -1d, null)]
    [InlineData(TableKind.Table, null, null)]
    [InlineData(TableKind.Table, double.NaN, null)]
    [InlineData(TableKind.Table, double.PositiveInfinity, null)]
    [InlineData(TableKind.Table, 0d, 0L)]
    [InlineData(TableKind.Table, 999383600d, 999383600L)]
    [InlineData(TableKind.Table, 12.5d, 13L)]
    [InlineData(TableKind.View, 100d, null)]
    [InlineData(TableKind.View, -1d, null)]
    public void RowEstimates(TableKind kind, double? reltuples, long? expected) =>
        Assert.Equal(expected, CatalogMapper.RowEstimate(kind, reltuples));

    [Fact]
    public void RowEstimateClampsHugeValues()
    {
        Assert.Equal(long.MaxValue, CatalogMapper.RowEstimate(TableKind.Table, 1e30));
        Assert.Equal(long.MaxValue, CatalogMapper.RowEstimate(TableKind.Table, 9223372036854775808.0));
    }

    [Fact]
    public void SchemasAreFilteredAndSorted()
    {
        var schemas = CatalogMapper.MapSchemas(
        [
            new SchemaRow("sales", true, 3),
            new SchemaRow("pg_catalog", true, 60),
            new SchemaRow("public", true, 0),
            new SchemaRow("sys", true, 2),
            new SchemaRow("audit", false, 4),
        ]);

        Assert.Equal(
            [new SchemaSummary("audit", 4, false), new SchemaSummary("public", 0, true), new SchemaSummary("sales", 3, true)],
            schemas);
    }

    [Fact]
    public void TablesAreMappedAndSortedOrdinally()
    {
        var tables = CatalogMapper.MapTables(
        [
            new RelationRow("sales", true, "orders", "r", 1200),
            new RelationRow("public", true, "Zeta", "r", -1),
            new RelationRow("public", true, "alpha", "v", 5),
            new RelationRow("empty", true, null, null, null),
            new RelationRow("public", true, "orders_pkey", "i", 1200),
        ], includeWithoutUsage: true);

        Assert.Equal(
            [
                new TableSummary("public", "Zeta", TableKind.Table, null),
                new TableSummary("public", "alpha", TableKind.View, null),
                new TableSummary("sales", "orders", TableKind.Table, 1200),
            ],
            tables);
    }

    [Fact]
    public void TablesWithoutUsageAreLeftOutWhenAsked()
    {
        IReadOnlyList<RelationRow> rows =
        [
            new RelationRow("locked", false, "secrets", "r", 1),
            new RelationRow("public", true, "orders", "r", 1),
        ];

        Assert.Equal(["orders"], CatalogMapper.MapTables(rows, includeWithoutUsage: false).Select(t => t.Name));
        Assert.Equal(2, CatalogMapper.MapTables(rows, includeWithoutUsage: true).Count);
    }

    [Fact]
    public void MissingSchemaIsInvalidSchemaName()
    {
        var ex = Assert.Throws<IntrospectionException>(() => CatalogMapper.EnsureReadable([], "gone", "admin"));
        Assert.Equal("3F000", ex.SqlState);
        Assert.Contains("gone", ex.Message, StringComparison.Ordinal);
        Assert.Equal(CatalogMapper.SchemaGoneHint, ex.Hint);
    }

    [Fact]
    public void SchemaWithoutUsageIsPermissionDeniedWithGrantHint()
    {
        var ex = Assert.Throws<IntrospectionException>(() =>
            CatalogMapper.EnsureReadable([new RelationRow("Sales Data", false, "orders", "r", 1)], "Sales Data", "reporting"));

        Assert.True(ex.IsPermissionDenied);
        Assert.Equal("Ask an administrator to run: GRANT USAGE ON SCHEMA \"Sales Data\" TO reporting;", ex.Hint);
    }

    [Fact]
    public void ReadableSchemaPasses() =>
        CatalogMapper.EnsureReadable([new RelationRow("public", true, null, null, null)], "public", "admin");

    [Fact]
    public void GrantHintQuotesTheRole()
    {
        Assert.Equal("Ask an administrator to run: GRANT USAGE ON SCHEMA sales TO \"user\";", CatalogMapper.GrantUsageHint("sales", "user"));
        Assert.Contains("<role>", CatalogMapper.GrantUsageHint("sales", string.Empty), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("btree", new[] { "customer_id", "placed_at" }, new string[0], "btree (customer_id, placed_at)")]
    [InlineData("btree_index", new[] { "id" }, new[] { "value" }, "btree_index (id) INCLUDE (value)")]
    [InlineData(null, new[] { "id" }, new string[0], "(id)")]
    [InlineData("  ", new[] { "lower(title)" }, new string[0], "(lower(title))")]
    [InlineData("btree", new[] { "\"Order Id\"" }, new[] { "a", "b" }, "btree (\"Order Id\") INCLUDE (a, b)")]
    public void Definitions(string? accessMethod, string[] keys, string[] includes, string expected) =>
        Assert.Equal(expected, CatalogMapper.FormatDefinition(accessMethod, keys, includes));

    private static IndexColumnRow Ix(
        string index,
        int position,
        string? column,
        string? text = null,
        string table = "orders",
        bool unique = false,
        bool primary = false,
        bool valid = true,
        bool partial = false,
        string? am = "btree_index",
        int keys = 1) =>
        new(table, index, unique, primary, valid, partial, am, keys, position, column, text ?? (column is null ? null : SqlIdentifier.Quote(column)));

    [Fact]
    public void IndexesGroupKeysAndIncludesInOrderWithPrimaryFirst()
    {
        var built = CatalogMapper.BuildIndexes(
        [
            Ix("orders_customer_idx", 2, "placed_at", keys: 2),
            Ix("orders_customer_idx", 1, "customer_id", keys: 2),
            Ix("orders_pkey", 2, "total", unique: true, primary: true),
            Ix("orders_pkey", 1, "id", unique: true, primary: true),
            Ix("orders_lower_idx", 1, null, "lower(email)"),
            Ix("a_pkey", 1, "id", table: "accounts", unique: true, primary: true),
        ]);

        Assert.Equal(["a_pkey", "orders_pkey", "orders_customer_idx", "orders_lower_idx"], built.Select(b => b.Info.Name));

        var pkey = built[1].Info;
        Assert.Equal(["id"], pkey.Columns);
        Assert.True(pkey.IsPrimary);
        Assert.True(pkey.IsUnique);
        Assert.Equal("btree_index (id) INCLUDE (total)", pkey.Definition);

        Assert.Equal(["customer_id", "placed_at"], built[2].Info.Columns);
        Assert.Equal("btree_index (customer_id, placed_at)", built[2].Info.Definition);

        Assert.Equal(["lower(email)"], built[3].Info.Columns);
        Assert.Equal([null], built[3].KeyColumnNames);
    }

    [Fact]
    public void IndexColumnsAreQuotedInTheDefinitionOnly()
    {
        var built = Assert.Single(CatalogMapper.BuildIndexes([Ix("ix", 1, "Order Id", am: null)]));
        Assert.Equal(["Order Id"], built.Info.Columns);
        Assert.Equal("(\"Order Id\")", built.Info.Definition);
    }

    [Fact]
    public void ExpressionWithoutTextShowsAPlaceholder()
    {
        var built = Assert.Single(CatalogMapper.BuildIndexes([Ix("ix", 1, null, text: null, am: null)]));
        Assert.Equal([CatalogMapper.UnknownExpression], built.Info.Columns);
        Assert.Equal("(" + CatalogMapper.UnknownExpression + ")", built.Info.Definition);
    }

    [Fact]
    public void SchemaDetailDerivesPrimaryUniqueAndForeignKeyFlags()
    {
        IReadOnlyList<RelationRow> relations =
        [
            new("sales", true, "orders", "r", 10),
            new("sales", true, "customers", "r", 5),
            new("sales", true, "order_totals", "v", null),
            new("sales", true, "empty_table", "r", 0),
        ];
        IReadOnlyList<ColumnRow> columns =
        [
            new("orders", "total", 3, "numeric(12,2)", false),
            new("orders", "id", 1, "uuid", true),
            new("orders", "customer_id", 2, "uuid", true),
            new("orders", "code", 4, "character varying(40)", true),
            new("orders", "email", 5, "text", false),
            new("orders", "slug", 6, "text", false),
            new("orders", "pending_key", 7, "text", false),
            new("customers", "id", 1, "uuid", true),
            new("order_totals", "total", 1, "numeric", false),
        ];
        IReadOnlyList<IndexColumnRow> indexes =
        [
            Ix("orders_pkey", 1, "id", unique: true, primary: true),
            Ix("orders_code_key", 1, "code", unique: true),
            Ix("orders_cust_code_key", 1, "customer_id", unique: true, keys: 2),
            Ix("orders_cust_code_key", 2, "code", unique: true, keys: 2),
            Ix("orders_lower_email_key", 1, null, "lower(email)", unique: true),
            Ix("orders_slug_partial_key", 1, "slug", unique: true, partial: true),
            Ix("orders_pending_key", 1, "pending_key", unique: true, valid: false),
            Ix("customers_pkey", 1, "id", table: "customers", unique: true, primary: true),
        ];
        IReadOnlyList<ForeignKeyRow> fks =
        [
            new("orders", "orders_a_fk", "customer_id", "sales", "customers", "id"),
            new("orders", "orders_b_fk", "customer_id", "other", "people", "id"),
        ];

        var detail = CatalogMapper.MapSchemaDetail("sales", relations, columns, indexes, fks);

        Assert.Equal("sales", detail.Schema);
        Assert.Equal(["customers", "empty_table", "order_totals", "orders"], detail.Tables.Keys.Order(StringComparer.Ordinal));
        Assert.Empty(detail.Tables["empty_table"].Columns);
        Assert.Empty(detail.Tables["order_totals"].Indexes);

        var orders = detail.Tables["orders"];
        Assert.Equal(["id", "customer_id", "total", "code", "email", "slug", "pending_key"], orders.Columns.Select(c => c.Name));
        Assert.Equal([1, 2, 3, 4, 5, 6, 7], orders.Columns.Select(c => c.Ordinal));

        var byName = orders.Columns.ToDictionary(c => c.Name);
        Assert.Equal(new ColumnInfo("id", 1, "uuid", false, true, false, null), byName["id"]);
        Assert.Equal(new ColumnInfo("customer_id", 2, "uuid", false, false, false, new ForeignKeyTarget("sales", "customers", "id")), byName["customer_id"]);
        Assert.Equal(new ColumnInfo("total", 3, "numeric(12,2)", true, false, false, null), byName["total"]);
        Assert.True(byName["code"].IsUnique);
        Assert.False(byName["email"].IsUnique); // Expression index.
        Assert.False(byName["slug"].IsUnique); // Partial index.
        Assert.False(byName["pending_key"].IsUnique); // Still building (invalid).

        Assert.Equal("orders_pkey", orders.Indexes[0].Name);
        Assert.Equal(6, orders.Indexes.Count);
    }

    [Fact]
    public void SchemaDetailWithoutForeignKeysHasNoTargets()
    {
        var detail = CatalogMapper.MapSchemaDetail(
            "public",
            [new RelationRow("public", true, "t", "r", 1)],
            [new ColumnRow("t", "a", 1, "integer", false)],
            [],
            foreignKeys: null);

        Assert.Null(Assert.Single(detail.Tables["t"].Columns).ForeignKey);
    }

    [Fact]
    public void SchemaDetailIgnoresNonRelationRows()
    {
        var detail = CatalogMapper.MapSchemaDetail(
            "public",
            [new RelationRow("public", true, null, null, null), new RelationRow("public", true, "seq", "S", null)],
            [],
            [],
            []);

        Assert.Empty(detail.Tables);
    }
}
