using System.Data;
using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Stoat.Core.Auth;
using Stoat.Core.Connections;
using Stoat.Core.Schema;
using Stoat.Data.Aws;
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

    [Theory]
    [InlineData("0A000")]
    [InlineData("42P01")]
    [InlineData("42883")]
    [InlineData("42703")]
    [InlineData("42704")]
    public async Task StickyFallbackDegradesAndSkipsPrimaryOnSubsequentCalls(string sqlState)
    {
        var source = new FakeCatalogSessionSource(Profiles.Create());
        source.OnQuery = (sql, _) =>
        {
            if (sql == CatalogQueries.Schemas.Sql)
            {
                throw new PostgresException("unsupported", "ERROR", "ERROR", sqlState);
            }

            return [["public", true, 3]];
        };
        await using var introspector = new DsqlSchemaIntrospector(source, NullLogger.Instance);

        var first = await introspector.ListSchemasAsync(TestContext.Current.CancellationToken);
        var second = await introspector.ListSchemasAsync(TestContext.Current.CancellationToken);

        Assert.Single(first);
        Assert.Equal("public", first[0].Name);
        Assert.Single(second);
        Assert.Equal(
            [CatalogQueries.Schemas.Sql, CatalogQueries.Schemas.FallbackSql!, CatalogQueries.Schemas.FallbackSql!],
            source.ExecutedSql);
    }

    [Fact]
    public async Task NonMissingFeatureErrorDoesNotDegradeAndMapsToIntrospectionException()
    {
        var source = new FakeCatalogSessionSource(Profiles.Create());
        source.OnQuery = (_, _) => throw new PostgresException("permission denied", "ERROR", "ERROR", "42501");
        await using var introspector = new DsqlSchemaIntrospector(source, NullLogger.Instance);

        var ex = await Assert.ThrowsAsync<IntrospectionException>(() =>
            introspector.ListSchemasAsync(TestContext.Current.CancellationToken));

        Assert.Equal("42501 insufficient_privilege", ex.Code);
        Assert.Equal([CatalogQueries.Schemas.Sql], source.ExecutedSql);
    }

    [Fact]
    public async Task GetSchemaDetailToleratesForeignKeyMissingFeatureButFailsOnFatalError()
    {
        var source = new FakeCatalogSessionSource(Profiles.Create());
        source.OnQuery = (sql, _) =>
        {
            if (sql == CatalogQueries.SchemaRelations.Sql)
            {
                return [["public", true, "orders", "r", 10.0]];
            }

            if (sql == CatalogQueries.Columns.Sql)
            {
                return [["orders", "id", 1, "bigint", false]];
            }

            if (sql == CatalogQueries.Indexes.Sql)
            {
                return [["orders", "orders_pkey", true, true, false, false, "btree_index", 1, 1, "id", "ASC"]];
            }

            if (sql == CatalogQueries.ForeignKeys.Sql)
            {
                throw new PostgresException("unsupported", "ERROR", "ERROR", "0A000");
            }

            return [];
        };
        await using var introspector = new DsqlSchemaIntrospector(source, NullLogger.Instance);

        var detail = await introspector.GetSchemaDetailAsync("public", TestContext.Current.CancellationToken);
        Assert.True(detail.Tables.ContainsKey("orders"));
        Assert.All(detail.Tables["orders"].Columns, c => Assert.Null(c.ForeignKey));

        source.OnQuery = (sql, _) =>
        {
            if (sql == CatalogQueries.SchemaRelations.Sql)
            {
                return [["public", true, "orders", "r", 10.0]];
            }

            if (sql == CatalogQueries.ForeignKeys.Sql)
            {
                throw new PostgresException("admin shutdown", "FATAL", "FATAL", "57P01");
            }

            return [];
        };

        var fatal = await Assert.ThrowsAsync<IntrospectionException>(() =>
            introspector.GetSchemaDetailAsync("public", TestContext.Current.CancellationToken));
        Assert.Equal("57P01", fatal.Code);
    }

    [Fact]
    public async Task ListTablesFiltersSystemSchemasAndChecksSchemaAccess()
    {
        var source = new FakeCatalogSessionSource(Profiles.Create());
        source.OnQuery = (sql, schema) =>
        {
            if (sql == CatalogQueries.AllRelations.Sql)
            {
                return
                [
                    ["pg_catalog", true, "pg_class", "r", null],
                    ["sys", true, "internal", "r", null],
                    ["private_schema", false, "secret", "r", null],
                    ["public", true, "orders", "r", 5.0],
                ];
            }

            if (schema == "missing")
            {
                return [];
            }

            return [[schema!, false, null, null, null]];
        };
        await using var introspector = new DsqlSchemaIntrospector(source, NullLogger.Instance);

        var all = await introspector.ListTablesAsync(null, TestContext.Current.CancellationToken);
        var table = Assert.Single(all);
        Assert.Equal("public", table.Schema);
        Assert.Equal("orders", table.Name);

        var missingEx = await Assert.ThrowsAsync<IntrospectionException>(() =>
            introspector.ListTablesAsync("missing", TestContext.Current.CancellationToken));
        Assert.Equal("3F000 invalid_schema_name", missingEx.Code);

        var deniedEx = await Assert.ThrowsAsync<IntrospectionException>(() =>
            introspector.ListTablesAsync("private_schema", TestContext.Current.CancellationToken));
        Assert.Equal("42501 insufficient_privilege", deniedEx.Code);
    }

    [Fact]
    public async Task AuthExceptionPreservesTypeAndIsNotWrappedInIntrospectionException()
    {
        var source = new FakeCatalogSessionSource(Profiles.Create())
        {
            OpenError = new AuthException(AuthFailureKind.SsoExpired, AuthCodes.SsoTokenExpired, "SSO expired"),
        };
        await using var introspector = new DsqlSchemaIntrospector(source, NullLogger.Instance);

        var ex = await Assert.ThrowsAsync<AuthException>(() =>
            introspector.ListSchemasAsync(TestContext.Current.CancellationToken));
        Assert.Equal(AuthFailureKind.SsoExpired, ex.Kind);
    }

    private static string[] Aliases(string sql) => [.. AliasPattern().Matches(sql).Select(m => m.Groups[1].Value)];

    private sealed class FakeCatalogSessionSource(ConnectionProfile connection) : ICatalogSessionSource
    {
        public ConnectionProfile Connection { get; } = connection;

        public Exception? OpenError { get; set; }

        public List<string> ExecutedSql { get; } = [];

        public Func<string, string?, object?[][]>? OnQuery { get; set; }

        public ValueTask<ICatalogSession> OpenSessionAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (OpenError is not null)
            {
                return ValueTask.FromException<ICatalogSession>(OpenError);
            }

            return ValueTask.FromResult<ICatalogSession>(new FakeCatalogSession(this));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private sealed class FakeCatalogSession(FakeCatalogSessionSource owner) : ICatalogSession
        {
            public Task<IReadOnlyList<T>> ExecuteAsync<T>(string sql, string? schema, Func<IDataRecord, T> read, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                owner.ExecutedSql.Add(sql);
                var rows = owner.OnQuery?.Invoke(sql, schema) ?? [];
                var list = new List<T>(rows.Length);
                foreach (var values in rows)
                {
                    list.Add(read(new ArrayDataRecord(values)));
                }

                return Task.FromResult<IReadOnlyList<T>>(list);
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class ArrayDataRecord(object?[] values) : IDataRecord
    {
        public int FieldCount => values.Length;

        public object this[int i] => values[i]!;

        public object this[string name] => throw new NotImplementedException();

        public bool GetBoolean(int i) => (bool)values[i]!;

        public byte GetByte(int i) => (byte)values[i]!;

        public long GetBytes(int i, long fieldOffset, byte[]? buffer, int bufferoffset, int length) => throw new NotImplementedException();

        public char GetChar(int i) => (char)values[i]!;

        public long GetChars(int i, long fieldoffset, char[]? buffer, int bufferoffset, int length) => throw new NotImplementedException();

        public IDataReader GetData(int i) => throw new NotImplementedException();

        public string GetDataTypeName(int i) => throw new NotImplementedException();

        public DateTime GetDateTime(int i) => (DateTime)values[i]!;

        public decimal GetDecimal(int i) => (decimal)values[i]!;

        public double GetDouble(int i) => (double)values[i]!;

        [return: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)]
        public Type GetFieldType(int i) => values[i]?.GetType() ?? typeof(object);

        public float GetFloat(int i) => (float)values[i]!;

        public Guid GetGuid(int i) => (Guid)values[i]!;

        public short GetInt16(int i) => (short)values[i]!;

        public int GetInt32(int i) => (int)values[i]!;

        public long GetInt64(int i) => (long)values[i]!;

        public string GetName(int i) => string.Empty;

        public int GetOrdinal(string name) => throw new NotImplementedException();

        public string GetString(int i) => (string)values[i]!;

        public object GetValue(int i) => values[i]!;

        public int GetValues(object[] values1) => throw new NotImplementedException();

        public bool IsDBNull(int i) => values[i] is null or DBNull;
    }

    [GeneratedRegex(@"\b(INSERT|UPDATE|DELETE|CREATE|ALTER|DROP|GRANT|REVOKE|SET|TRUNCATE)\b", RegexOptions.IgnoreCase)]
    private static partial Regex WriteKeyword();

    [GeneratedRegex(@"\b(has_schema_privilege|format_type|pg_get_indexdef)\b")]
    private static partial Regex UndocumentedFunction();

    [GeneratedRegex(@"\bAS (\w+)(?=,|\s+FROM|\s*$)", RegexOptions.Multiline)]
    private static partial Regex AliasPattern();
}
