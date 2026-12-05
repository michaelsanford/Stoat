using System.Net.Sockets;
using System.Security.Authentication;
using Npgsql;
using Stoat.Core.Auth;
using Stoat.Core.Execution;
using Stoat.Data.Execution;

namespace Stoat.Data.Tests.Execution;

public sealed class QueryErrorMapperTests
{
    private static PostgresException Pg(string sqlState, string message = "boom", string? detail = null, string? hint = null, int position = 0) =>
        new(message, "ERROR", "ERROR", sqlState, detail, hint, position);

    [Theory]
    [InlineData("42601", QueryErrorKind.Syntax)]
    [InlineData("42000", QueryErrorKind.Syntax)]
    [InlineData("42804", QueryErrorKind.Syntax)]
    [InlineData("42P10", QueryErrorKind.Syntax)]
    [InlineData("42P01", QueryErrorKind.UndefinedObject)]
    [InlineData("42703", QueryErrorKind.UndefinedObject)]
    [InlineData("42883", QueryErrorKind.UndefinedObject)]
    [InlineData("42704", QueryErrorKind.UndefinedObject)]
    [InlineData("42P02", QueryErrorKind.UndefinedObject)]
    [InlineData("3F000", QueryErrorKind.UndefinedObject)]
    [InlineData("3D000", QueryErrorKind.UndefinedObject)]
    [InlineData("42501", QueryErrorKind.Permission)]
    [InlineData("40001", QueryErrorKind.Conflict)]
    [InlineData("40P01", QueryErrorKind.Conflict)]
    [InlineData("25006", QueryErrorKind.ReadOnly)]
    [InlineData("0A000", QueryErrorKind.Unsupported)]
    [InlineData("54000", QueryErrorKind.Limit)]
    [InlineData("54011", QueryErrorKind.Limit)]
    [InlineData("53200", QueryErrorKind.Limit)]
    [InlineData("53300", QueryErrorKind.Limit)]
    [InlineData("57014", QueryErrorKind.Timeout)]
    [InlineData("08006", QueryErrorKind.Connection)]
    [InlineData("08P01", QueryErrorKind.Connection)]
    [InlineData("XX000", QueryErrorKind.Other)]
    [InlineData("23505", QueryErrorKind.Other)]
    [InlineData("", QueryErrorKind.Other)]
    [InlineData(null, QueryErrorKind.Other)]
    public void ClassifiesBySqlState(string? sqlState, QueryErrorKind expected) =>
        Assert.Equal(expected, QueryErrorMapper.Classify(sqlState));

    [Fact]
    public void CopiesServerFieldsVerbatim()
    {
        var error = QueryErrorMapper.FromPostgres(Pg("42P01", "relation \"acme_orders\" does not exist", "some detail", "some hint", 15), 2);

        Assert.Equal(new QueryError(2, "42P01", "relation \"acme_orders\" does not exist", "some detail", "some hint", 15, QueryErrorKind.UndefinedObject), error);
    }

    [Fact]
    public void ZeroPositionAndBlankFieldsBecomeNull()
    {
        var error = QueryErrorMapper.FromPostgres(Pg("XX000", detail: " ", hint: ""), 0);

        Assert.Null(error.Position);
        Assert.Null(error.Detail);
        Assert.Null(error.Hint);
    }

    [Fact]
    public void ConflictKeepsTheDsqlCodeInTheMessage()
    {
        var error = QueryErrorMapper.FromPostgres(Pg("40001", "change conflicts with another transaction (OC000)"), 0);

        Assert.Equal(QueryErrorKind.Conflict, error.Kind);
        Assert.Contains("OC000", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RedactsCredentialsInServerText()
    {
        var error = QueryErrorMapper.FromPostgres(Pg("XX000", "bad X-Amz-Signature=abcdef0123 in request"), 0);

        Assert.DoesNotContain("abcdef0123", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, 16, null)]
    [InlineData(5, 16, null)]
    [InlineData(16, 16, null)]
    [InlineData(17, 16, 1)]
    [InlineData(30, 16, 14)]
    [InlineData(7, 0, 7)]
    public void AdjustsPositionsForThePrefix(int position, int prefix, int? expected) =>
        Assert.Equal(expected, QueryErrorMapper.AdjustPosition(position, prefix));

    [Fact]
    public void ExplainPositionIsRelativeToTheUserStatement()
    {
        // "SELEC 1" sent as "EXPLAIN ANALYZE SELEC 1": the server points at 17, the user's statement at 1.
        var prefix = DsqlQueryExecutor.ExplainPrefix.Length;
        var error = QueryErrorMapper.FromPostgres(Pg("42601", position: prefix + 1), 0, prefix);

        Assert.Equal(1, error.Position);
    }

    [Fact]
    public void FindsAPostgresErrorInsideWrappers()
    {
        var wrapped = new OperationCanceledException("Query was cancelled", Pg("57014", "canceling statement due to statement timeout"));

        var error = QueryErrorMapper.FromException(wrapped, 1);

        Assert.NotNull(error);
        Assert.Equal(QueryErrorKind.Timeout, error.Kind);
        Assert.Equal("57014", error.SqlState);
    }

    [Fact]
    public void SocketFailureIsAConnectionError()
    {
        var error = QueryErrorMapper.FromException(new NpgsqlException("Failed to connect", new SocketException((int)SocketError.ConnectionRefused)), 0);

        Assert.NotNull(error);
        Assert.Equal(QueryErrorKind.Connection, error.Kind);
        Assert.Null(error.SqlState);
        Assert.Null(error.Position);
        Assert.Contains("ConnectionRefused", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TlsFailureIsAConnectionError()
    {
        var error = QueryErrorMapper.FromException(new NpgsqlException("SSL", new AuthenticationException("remote certificate invalid")), 0);

        Assert.Equal(QueryErrorKind.Connection, error?.Kind);
        Assert.Contains("TLS", error!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TimeoutAndBareNpgsqlFailuresAreConnectionErrors()
    {
        Assert.Equal(QueryErrorKind.Connection, QueryErrorMapper.FromException(new NpgsqlException("read", new TimeoutException()), 0)?.Kind);
        Assert.Equal(QueryErrorKind.Connection, QueryErrorMapper.FromException(new NpgsqlException("Exception while reading from stream"), 0)?.Kind);
        Assert.Equal(QueryErrorKind.Connection, QueryErrorMapper.FromException(new IOException("reset"), 0)?.Kind);
    }

    [Fact]
    public void ConnectionMessagesAreRedacted()
    {
        var error = QueryErrorMapper.FromException(new NpgsqlException("Password=hunter2;Host=acme"), 0);

        Assert.DoesNotContain("hunter2", error!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void UnrelatedExceptionsAreNotMapped() =>
        Assert.Null(QueryErrorMapper.FromException(new InvalidOperationException("bug"), 0));

    [Fact]
    public void FindsAWrappedTokenFailure()
    {
        var auth = new AuthException(AuthFailureKind.SsoExpired, "ExpiredToken", "expired");

        Assert.Same(auth, QueryErrorMapper.FindAuthException(new NpgsqlException("open failed", auth)));
        Assert.Null(QueryErrorMapper.FindAuthException(new NpgsqlException("open failed")));
    }
}
