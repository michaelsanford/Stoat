using Stoat.Data.Schema;

namespace Stoat.Data.Tests;

public sealed class NpgsqlSwitchesTests
{
    [Fact]
    public void Sql_rewriting_is_off_once_the_assembly_loads()
    {
        Assert.True(NpgsqlSwitches.SqlRewritingDisabled);
        NpgsqlSwitches.EnsureSqlRewritingDisabled();
    }

    [Fact]
    public void Catalogue_markers_become_positional_parameters()
    {
        Assert.Equal("a <> ALL($1) AND b = $2", CatalogQueries.Bind("a <> ALL(@hidden) AND b = @schema", out var hidden, out var schema));
        Assert.True(hidden);
        Assert.True(schema);

        Assert.Equal("b = $1 OR c = $1", CatalogQueries.Bind("b = @schema OR c = @schema", out hidden, out schema));
        Assert.False(hidden);
        Assert.True(schema);
    }

    [Fact]
    public void Every_catalogue_query_binds_without_named_markers()
    {
        foreach (var query in new[] { CatalogQueries.Schemas, CatalogQueries.AllRelations, CatalogQueries.SchemaRelations, CatalogQueries.Columns, CatalogQueries.Indexes, CatalogQueries.ForeignKeys })
        {
            foreach (var sql in new[] { query.Sql, query.FallbackSql }.OfType<string>())
            {
                Assert.DoesNotContain("@", CatalogQueries.Bind(sql, out _, out _), StringComparison.Ordinal);
            }
        }
    }
}
