using System.Data.Common;
using System.Runtime.CompilerServices;
using Stoat.Core.Auth;
using Stoat.Core.Diagnostics;

namespace Stoat.Core.Tests.Diagnostics;

public sealed class CrashReportBuilderTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 5, 14, 3, 22, TimeSpan.FromHours(-5));

    private static readonly CrashEnvironment Environment =
        new("1.2.3+abc123", "Microsoft Windows 10.0.26300", "X64 (process X64)", ".NET 11.0.0", "C:\\Users\\alex");

    private static CrashReport Build(Exception ex, Func<Exception, string?>? codeOf = null) =>
        CrashReportBuilder.Build(ex, CrashKind.Fatal, "UI thread", At, Environment, codeOf);

    [Fact]
    public void Header_lists_the_machine_facts_and_utc_time()
    {
        var report = Build(Thrown(() => throw new InvalidOperationException("Call from invalid thread")));

        Assert.StartsWith(CrashReportBuilder.Heading, report.Text, StringComparison.Ordinal);
        Assert.Contains("Kind: Fatal", report.Text, StringComparison.Ordinal);
        Assert.Contains("Source: UI thread", report.Text, StringComparison.Ordinal);
        Assert.Contains("Time: 2026-12-05 19:03:22Z", report.Text, StringComparison.Ordinal);
        Assert.Contains("Version: 1.2.3+abc123", report.Text, StringComparison.Ordinal);
        Assert.Contains("OS: Microsoft Windows 10.0.26300", report.Text, StringComparison.Ordinal);
        Assert.Contains("Architecture: X64 (process X64)", report.Text, StringComparison.Ordinal);
        Assert.Contains("Runtime: .NET 11.0.0", report.Text, StringComparison.Ordinal);
        Assert.Contains("System.InvalidOperationException (HResult 0x80131509)", report.Text, StringComparison.Ordinal);
        Assert.Contains("Message: Call from invalid thread", report.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Frames_carry_method_names_and_file_names_only()
    {
        var report = Build(Thrown(ThrowFromNamedMethod));

        Assert.Contains($"at {typeof(CrashReportBuilderTests).FullName}.{nameof(ThrowFromNamedMethod)}", report.Text, StringComparison.Ordinal);
        Assert.Contains("in CrashReportBuilderTests.cs:line ", report.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(Path.DirectorySeparatorChar + "CrashReportBuilderTests.cs", report.Text, StringComparison.Ordinal);
        Assert.Equal($"System.InvalidOperationException in {typeof(CrashReportBuilderTests).FullName}.{nameof(ThrowFromNamedMethod)}", report.Summary);
    }

    [Fact]
    public async Task Async_frames_are_folded_to_their_method()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(ThrowAsync);
        var report = Build(ex);

        Assert.Contains($"at {typeof(CrashReportBuilderTests).FullName}.{nameof(ThrowAsync)}", report.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("d__", report.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Database_exception_gives_sqlstate_but_never_its_message_or_detail()
    {
        var db = new FakeDbException(
            "duplicate key value violates unique constraint \"users_email_key\"",
            "Key (email)=(alex@acme.example) already exists. SELECT * FROM users WHERE ssn = '123-45-6789'",
            "23505");
        var report = Build(Thrown(() => throw db));

        Assert.Contains("Code: 23505", report.Text, StringComparison.Ordinal);
        Assert.Contains("Message: (left out)", report.Text, StringComparison.Ordinal);
        AssertNone(report.Text, "duplicate key", "users_email_key", "alex@acme.example", "SELECT", "123-45-6789");
    }

    [Fact]
    public void Postgres_like_exception_by_name_leaks_nothing()
    {
        var report = Build(Thrown(() => throw new PostgresException("INSERT INTO orders VALUES (42, 'card 4111111111111111')")));

        AssertNone(report.Text, "INSERT", "4111111111111111", "secret@acme.example", "Failing row");
    }

    [Fact]
    public void Auth_exception_gives_its_code_only()
    {
        var auth = new AuthException(AuthFailureKind.AccessDenied, "dsql:DbConnectAdmin", "Role arn:aws:iam::111122223333:role/acme-admin with profile acme-prod denied");
        var report = Build(auth);

        Assert.Contains("Code: dsql:DbConnectAdmin", report.Text, StringComparison.Ordinal);
        AssertNone(report.Text, "111122223333", "acme-admin", "acme-prod");
    }

    [Fact]
    public void Hook_codes_are_used_and_unsafe_hook_codes_are_dropped()
    {
        Assert.Contains("Code: ThrottlingException", Build(new TimeoutException(), _ => "ThrottlingException").Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Code:", Build(new TimeoutException(), _ => "row (42, 'x')").Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Code:", Build(new TimeoutException(), _ => throw new InvalidOperationException()).Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Inner_exceptions_are_walked()
    {
        var ex = new InvalidOperationException("outer", new TimeoutException("inner", new InvalidDataException("SELECT secret")));
        var report = Build(ex);

        Assert.Contains("Inner exception: System.TimeoutException", report.Text, StringComparison.Ordinal);
        Assert.Contains("    Inner exception: System.IO.InvalidDataException", report.Text, StringComparison.Ordinal);
        AssertNone(report.Text, "SELECT secret");
    }

    [Fact]
    public void Aggregate_exceptions_list_every_inner_exception()
    {
        var shared = new NotSupportedException("x");
        var ex = new AggregateException(new TimeoutException("a"), new AggregateException(shared), shared);
        var report = Build(ex);

        Assert.Contains("Inner exception 1 of 3: System.TimeoutException", report.Text, StringComparison.Ordinal);
        Assert.Contains("Inner exception 2 of 3: System.AggregateException", report.Text, StringComparison.Ordinal);
        Assert.Contains("Inner exception 1 of 1: System.NotSupportedException", report.Text, StringComparison.Ordinal);
        Assert.Contains("Inner exception 3 of 3: (repeated)", report.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Very_deep_chains_are_cut()
    {
        Exception ex = new TimeoutException("bottom");
        for (var i = 0; i < 50; i++)
        {
            ex = new InvalidOperationException("level", ex);
        }

        var report = Build(ex);

        Assert.Contains("(deeper inner exceptions left out)", report.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("TimeoutException", report.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Source_and_version_are_scrubbed_too()
    {
        var env = Environment with { AppVersion = "1.0 from C:\\Users\\alex\\build" };
        var report = CrashReportBuilder.Build(new TimeoutException(), CrashKind.NonFatal, "task for profile acme-prod", At, env);

        Assert.Contains("Kind: Non-fatal", report.Text, StringComparison.Ordinal);
        AssertNone(report.Text, "acme-prod", "alex");
    }

    [Theory]
    [InlineData("Acme.Foo+<RunAsync>d__12", "MoveNext", "Acme.Foo.RunAsync")]
    [InlineData("Acme.Foo", "Bar", "Acme.Foo.Bar")]
    [InlineData(null, "Bar", "Bar")]
    [InlineData("Acme.Foo+<RunAsync>d__12", "Other", "Acme.Foo+<RunAsync>d__12.Other")]
    public void Method_names(string? type, string method, string expected) =>
        Assert.Equal(expected, CrashReportBuilder.MethodName(type, method));

    private static void AssertNone(string text, params string[] forbidden)
    {
        foreach (var value in forbidden)
        {
            Assert.DoesNotContain(value, text, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static Exception Thrown(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            return ex;
        }

        throw new InvalidOperationException("Did not throw.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowFromNamedMethod() => throw new InvalidOperationException("named");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task ThrowAsync()
    {
        await Task.Yield();
        throw new InvalidOperationException("async");
    }

    private sealed class FakeDbException(string message, string detail, string sqlState) : DbException(message)
    {
        public string Detail { get; } = detail;

        public override string SqlState { get; } = sqlState;
    }
}
