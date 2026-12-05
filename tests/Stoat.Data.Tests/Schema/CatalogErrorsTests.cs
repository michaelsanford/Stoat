using System.Net.Sockets;
using System.Security.Authentication;
using Npgsql;
using Stoat.Core.Auth;
using Stoat.Core.Connections;
using Stoat.Core.Schema;
using Stoat.Data.Aws;
using Stoat.Data.Schema;

namespace Stoat.Data.Tests.Schema;

public sealed class CatalogErrorsTests
{
    private static PostgresException Pg(string sqlState, string message = "server says no") => new(message, "ERROR", "ERROR", sqlState);

    private static readonly CatalogQuery WithFallback = new("q", "SELECT 1", "SELECT 2");
    private static readonly CatalogQuery WithoutFallback = new("q", "SELECT 1");

    [Theory]
    [InlineData("0A000", true)]
    [InlineData("42P01", true)]
    [InlineData("42883", true)]
    [InlineData("42703", true)]
    [InlineData("42704", true)]
    [InlineData("42501", false)]
    [InlineData("57014", false)]
    [InlineData("08006", false)]
    [InlineData("40001", false)]
    public void FallBackOnlyForMissingFeatures(string sqlState, bool expected)
    {
        Assert.Equal(expected, CatalogErrors.ShouldFallBack(Pg(sqlState), WithFallback));
        Assert.False(CatalogErrors.ShouldFallBack(Pg(sqlState), WithoutFallback));
    }

    [Fact]
    public void NoFallBackForNonServerErrors()
    {
        Assert.False(CatalogErrors.ShouldFallBack(new NpgsqlException("boom"), WithFallback));
        Assert.False(CatalogErrors.ShouldFallBack(new TimeoutException(), WithFallback));
    }

    [Theory]
    [InlineData("0A000", true)]
    [InlineData("42P01", true)]
    [InlineData("42883", true)]
    [InlineData("42703", true)]
    [InlineData("42704", true)]
    [InlineData("42501", true)]
    [InlineData("57014", false)]
    [InlineData("53300", false)]
    [InlineData("40001", false)]
    public void ForeignKeyFailureTolerance(string sqlState, bool tolerated) =>
        Assert.Equal(tolerated, CatalogErrors.IsForeignKeyFailureTolerated(Pg(sqlState)));

    [Fact]
    public void ForeignKeyConnectionFailuresAreNotTolerated()
    {
        Assert.False(CatalogErrors.IsForeignKeyFailureTolerated(new NpgsqlException("broken", new SocketException((int)SocketError.ConnectionReset))));
        Assert.False(CatalogErrors.IsForeignKeyFailureTolerated(new OperationCanceledException()));
    }

    [Fact]
    public void ServerErrorKeepsSqlStateMessageAndHint()
    {
        var pg = new PostgresException("relation does not exist", "ERROR", "ERROR", "42P01", hint: "Check the name.");

        var ex = Assert.IsType<IntrospectionException>(CatalogErrors.Map(pg, Profiles.Create(), "public"));

        Assert.Equal("42P01", ex.SqlState);
        Assert.Equal("relation does not exist", ex.Message);
        Assert.Equal("Check the name.", ex.Hint);
        Assert.Same(pg, ex.InnerException);
    }

    [Fact]
    public void PermissionDeniedOnASchemaSuggestsAGrant()
    {
        var ex = Assert.IsType<IntrospectionException>(
            CatalogErrors.Map(Pg("42501", "permission denied for schema sales"), Profiles.Create(DbRoleKind.Custom, "reporting"), "sales"));

        Assert.True(ex.IsPermissionDenied);
        Assert.Equal("42501 insufficient_privilege", ex.Code);
        Assert.Equal("Ask an administrator to run: GRANT USAGE ON SCHEMA sales TO reporting;", ex.Hint);
    }

    [Fact]
    public void PermissionDeniedWithoutASchemaNamesTheRole()
    {
        var ex = Assert.IsType<IntrospectionException>(CatalogErrors.Map(Pg("42501"), Profiles.Create(DbRoleKind.Custom, "reporting"), null));
        Assert.Contains("reporting", ex.Hint, StringComparison.Ordinal);
    }

    [Fact]
    public void WrappedPostgresErrorIsFound()
    {
        var pg = Pg("3F000");
        var ex = Assert.IsType<IntrospectionException>(CatalogErrors.Map(new NpgsqlException("wrapped", pg), Profiles.Create(), "gone"));
        Assert.Equal("3F000", ex.SqlState);
        Assert.Equal(CatalogMapper.SchemaGoneHint, ex.Hint);
    }

    [Fact]
    public void AuthExceptionIsReturnedAsIsEvenWhenWrapped()
    {
        var auth = new AuthException(AuthFailureKind.SsoExpired, AuthCodes.SsoTokenExpired, "expired");

        Assert.Same(auth, CatalogErrors.Map(auth, Profiles.Create(), null));
        Assert.Same(auth, CatalogErrors.Map(new NpgsqlException("Exception while connecting", auth), Profiles.Create(), null));
        Assert.Same(auth, CatalogErrors.Map(new AggregateException(new NpgsqlException("x", auth)), Profiles.Create(), null));
    }

    [Fact]
    public void IntrospectionExceptionPassesThrough()
    {
        var original = new IntrospectionException("42501", "permission denied for schema x", "hint", null);
        Assert.Same(original, CatalogErrors.Map(original, Profiles.Create(), "x"));
    }

    [Fact]
    public void NetworkFailuresHaveNoSqlState()
    {
        var connection = Profiles.Create();

        var socket = Assert.IsType<IntrospectionException>(
            CatalogErrors.Map(new NpgsqlException("Failed to connect", new SocketException((int)SocketError.ConnectionRefused)), connection, null));
        Assert.Null(socket.SqlState);
        Assert.Contains(connection.Host, socket.Message, StringComparison.Ordinal);
        Assert.Equal("IntrospectionFailed", socket.Code);

        var timeout = Assert.IsType<IntrospectionException>(
            CatalogErrors.Map(new NpgsqlException("Exception while reading from stream", new TimeoutException()), connection, null));
        Assert.Null(timeout.SqlState);
        Assert.Contains("timed out", timeout.Message, StringComparison.Ordinal);

        var tls = Assert.IsType<IntrospectionException>(
            CatalogErrors.Map(new NpgsqlException("x", new AuthenticationException("bad cert")), connection, null));
        Assert.Contains("TLS", tls.Message, StringComparison.Ordinal);

        var other = Assert.IsType<IntrospectionException>(CatalogErrors.Map(new NpgsqlException("The connection was closed"), connection, null));
        Assert.Equal("The connection was closed", other.Message);
    }

    [Fact]
    public void UnrelatedExceptionsAreNotMapped() =>
        Assert.Null(CatalogErrors.Map(new InvalidCastException(), Profiles.Create(), null));

    [Fact]
    public void MessagesNeverContainTheToken()
    {
        var connection = Profiles.Create();
        Exception[] failures =
        [
            Pg("42501"),
            new NpgsqlException("Failed to connect", new SocketException((int)SocketError.HostNotFound)),
            new NpgsqlException("x", new TimeoutException()),
        ];

        foreach (var failure in failures)
        {
            var mapped = Assert.IsType<IntrospectionException>(CatalogErrors.Map(failure, connection, "public"));
            Assert.DoesNotContain("session-token-value", mapped.Message + mapped.Hint, StringComparison.Ordinal);
        }
    }
}
