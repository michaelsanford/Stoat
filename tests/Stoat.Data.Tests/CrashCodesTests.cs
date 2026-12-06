using Amazon.Runtime;
using Npgsql;
using Stoat.Core.Diagnostics;
using Stoat.Data.Diagnostics;

namespace Stoat.Data.Tests;

public sealed class CrashCodesTests
{
    private static readonly CrashEnvironment Environment = new("1.0.0", "TestOS", "X64", ".NET 11", null);

    [Fact]
    public void Real_postgres_exception_contributes_only_its_sqlstate()
    {
        var pg = new PostgresException(
            "duplicate key value violates unique constraint \"orders_pkey\" Key (id)=(secret-row-42)",
            "ERROR",
            "ERROR",
            "23505");

        var text = CrashReportBuilder.Build(pg, CrashKind.Fatal, "test", DateTimeOffset.UnixEpoch, Environment, CrashCodes.Of).Text;

        Assert.Contains("Npgsql.PostgresException", text, StringComparison.Ordinal);
        Assert.Contains("Code: 23505", text, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-row-42", text, StringComparison.Ordinal);
        Assert.DoesNotContain("orders_pkey", text, StringComparison.Ordinal);
        Assert.DoesNotContain("duplicate key", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Aws_service_exception_contributes_only_its_error_code()
    {
        var aws = new AmazonServiceException("User: arn:aws:sts::111122223333:assumed-role/acme-admin/me is not authorized")
        {
            ErrorCode = "AccessDeniedException",
        };

        var text = CrashReportBuilder.Build(aws, CrashKind.Fatal, "test", DateTimeOffset.UnixEpoch, Environment, CrashCodes.Of).Text;

        Assert.Contains("Code: AccessDeniedException", text, StringComparison.Ordinal);
        Assert.DoesNotContain("111122223333", text, StringComparison.Ordinal);
        Assert.DoesNotContain("acme-admin", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Other_exceptions_have_no_code() => Assert.Null(CrashCodes.Of(new InvalidOperationException()));
}
