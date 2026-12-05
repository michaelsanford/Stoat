using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using Stoat.Core.Schema;
using Stoat.Data.Schema;

namespace Stoat.Data.Tests.Schema;

public sealed partial class DsqlSchemaIntrospectorTests
{
    private static ISchemaIntrospector Create() =>
        new DsqlSchemaIntrospectorFactory(NullLoggerFactory.Instance)
            .Create(new FakeTokenSession(Profiles.Create(endpoint: "127.0.0.1")));

    [Fact]
    public async Task ServesTheSessionsConnection()
    {
        var connection = Profiles.Create();
        await using var introspector = new DsqlSchemaIntrospectorFactory(NullLoggerFactory.Instance).Create(new FakeTokenSession(connection));
        Assert.Same(connection, introspector.Connection);
    }

    [Fact]
    public async Task CallsAfterDisposeThrow()
    {
        var introspector = Create();
        await introspector.DisposeAsync();
        await introspector.DisposeAsync(); // Idempotent.

        await Assert.ThrowsAsync<ObjectDisposedException>(() => introspector.ListSchemasAsync(CancellationToken.None));
    }

    [Fact]
    public async Task CallerCancellationPropagates()
    {
        await using var introspector = Create();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => introspector.ListTablesAsync(null, cts.Token));
    }

    [Fact]
    public async Task SchemaDetailNeedsASchema()
    {
        await using var introspector = Create();
        await Assert.ThrowsAsync<ArgumentNullException>(() => introspector.GetSchemaDetailAsync(null!, CancellationToken.None));
    }

    public static TheoryData<string, string> Queries => new()
    {
        { CatalogQueries.Schemas.Name, CatalogQueries.Schemas.Sql },
        { CatalogQueries.Schemas.Name + " (fallback)", CatalogQueries.Schemas.FallbackSql! },
        { CatalogQueries.AllRelations.Name, CatalogQueries.AllRelations.Sql },
        { CatalogQueries.AllRelations.Name + " (fallback)", CatalogQueries.AllRelations.FallbackSql! },
        { CatalogQueries.SchemaRelations.Name, CatalogQueries.SchemaRelations.Sql },
        { CatalogQueries.SchemaRelations.Name + " (fallback)", CatalogQueries.SchemaRelations.FallbackSql! },
        { CatalogQueries.Columns.Name, CatalogQueries.Columns.Sql },
        { CatalogQueries.Columns.Name + " (fallback)", CatalogQueries.Columns.FallbackSql! },
        { CatalogQueries.Indexes.Name, CatalogQueries.Indexes.Sql },
        { CatalogQueries.Indexes.Name + " (fallback)", CatalogQueries.Indexes.FallbackSql! },
        { CatalogQueries.ForeignKeys.Name, CatalogQueries.ForeignKeys.Sql },
    };

    [Theory]
    [MemberData(nameof(Queries))]
    public void QueriesAreReadOnlySelectsWithBoundValues(string name, string sql)
    {
        Assert.False(string.IsNullOrWhiteSpace(name));
        Assert.StartsWith("SELECT ", sql.TrimStart(), StringComparison.Ordinal);
        Assert.DoesNotMatch(WriteKeyword(), sql);
        Assert.DoesNotContain(";", sql, StringComparison.Ordinal);
        Assert.True(sql.Contains("@schema", StringComparison.Ordinal) || sql.Contains("@hidden", StringComparison.Ordinal), "Every query is scoped by a bound parameter.");
    }

    [Fact]
    public void FallbacksReturnTheSameColumns()
    {
        foreach (var query in new[] { CatalogQueries.Schemas, CatalogQueries.AllRelations, CatalogQueries.SchemaRelations, CatalogQueries.Columns, CatalogQueries.Indexes })
        {
            Assert.Equal(Aliases(query.Sql), Aliases(query.FallbackSql!));
        }
    }

    [Fact]
    public void FallbacksAvoidTheUndocumentedFunctions()
    {
        foreach (var query in new[] { CatalogQueries.Schemas, CatalogQueries.AllRelations, CatalogQueries.SchemaRelations, CatalogQueries.Columns, CatalogQueries.Indexes })
        {
            Assert.DoesNotMatch(UndocumentedFunction(), query.FallbackSql!);
        }
    }

    private static string[] Aliases(string sql) => [.. AliasPattern().Matches(sql).Select(m => m.Groups[1].Value)];

    [GeneratedRegex(@"\b(INSERT|UPDATE|DELETE|CREATE|ALTER|DROP|GRANT|REVOKE|SET|TRUNCATE)\b", RegexOptions.IgnoreCase)]
    private static partial Regex WriteKeyword();

    [GeneratedRegex(@"\b(has_schema_privilege|format_type|pg_get_indexdef)\b")]
    private static partial Regex UndocumentedFunction();

    [GeneratedRegex(@"\bAS (\w+)(?=,|\s+FROM|\s*$)", RegexOptions.Multiline)]
    private static partial Regex AliasPattern();
}
