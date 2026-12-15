using Stoat.Core.Logging;

namespace Stoat.Core.Tests.Logging;

public sealed class RedactorTests
{
    // Fake values in the documented AWS formats; none of them is a real credential.
    private const string AccessKeyId = "AKIAIOSFODNN7EXAMPLE";
    private const string TempAccessKeyId = "ASIAZ3EXAMPLEKEY0001";
    private const string SecretKey = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY";
    private const string SessionToken = "IQoJb3JpZ2luX2VjEXAMPLEtokenAQoDYXdzEJr//////////wEaCXVzLWVhc3QtMSJHMEUCIQD+example==";
    private const string Signature = "5d672d79c15b13162d9279b0855cfba6789a8edb4c82c400e06b5924a6f2b5d7";

    private static readonly string DsqlToken =
        "abcdefghijklmnopqrstuvwxyz.dsql.us-east-1.on.aws/?Action=DbConnectAdmin"
        + "&X-Amz-Algorithm=AWS4-HMAC-SHA256"
        + $"&X-Amz-Credential={TempAccessKeyId}%2F20261204%2Fus-east-1%2Fdsql%2Faws4_request"
        + "&X-Amz-Date=20261204T130509Z&X-Amz-Expires=900"
        + $"&X-Amz-Security-Token={Uri.EscapeDataString(SessionToken)}"
        + "&X-Amz-SignedHeaders=host"
        + $"&X-Amz-Signature={Signature}";

    [Theory]
    [InlineData("key " + AccessKeyId + " used", "key AKIA[REDACTED] used")]
    [InlineData("(" + TempAccessKeyId + ")", "(ASIA[REDACTED])")]
    public void Access_key_ids_are_masked_keeping_the_prefix(string input, string expected)
    {
        Assert.Equal(expected, Redactor.Redact(input));
    }

    [Fact]
    public void Full_dsql_presigned_token_is_masked()
    {
        var redacted = Redactor.Redact($"Connecting with password {DsqlToken} now");

        AssertNoSecrets(redacted);
        Assert.Contains("abcdefghijklmnopqrstuvwxyz.dsql.us-east-1.on.aws/?Action=DbConnectAdmin", redacted, StringComparison.Ordinal);
        Assert.Contains("X-Amz-Signature=[REDACTED]", redacted, StringComparison.Ordinal);
        Assert.Contains("X-Amz-Credential=[REDACTED]", redacted, StringComparison.Ordinal);
        Assert.Contains("X-Amz-Security-Token=[REDACTED]", redacted, StringComparison.Ordinal);
        Assert.Contains("X-Amz-Expires=900", redacted, StringComparison.Ordinal);
        Assert.EndsWith(" now", redacted, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Host=x.dsql.us-east-1.on.aws;Username=admin;Password=secret-value;SSL Mode=VerifyFull", "Password=[REDACTED];")]
    [InlineData("Host=x;pwd = 'quoted secret; with separators';Port=5432", "pwd = [REDACTED];Port=5432")]
    [InlineData("password=\"q\"", "password=[REDACTED]")]
    public void Connection_string_passwords_are_masked(string input, string expectedFragment)
    {
        var redacted = Redactor.Redact(input);

        Assert.Contains(expectedFragment, redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void Password_containing_a_dsql_token_is_masked()
    {
        var redacted = Redactor.Redact($"Host=x;Password={DsqlToken};Database=postgres");

        AssertNoSecrets(redacted);
        Assert.EndsWith(";Database=postgres", redacted, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("aws_secret_access_key = " + SecretKey)]
    [InlineData("aws_secret_access_key=" + SecretKey)]
    [InlineData("aws_session_token = " + SessionToken)]
    [InlineData("{\"SecretAccessKey\": \"" + SecretKey + "\"}")]
    [InlineData("{\"sessionToken\":\"" + SessionToken + "\"}")]
    [InlineData("SessionToken: " + SessionToken)]
    public void Secret_assignments_are_masked(string input)
    {
        var redacted = Redactor.Redact(input);

        AssertNoSecrets(redacted);
        Assert.Contains(Redactor.Mask, redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void Credentials_file_block_is_masked()
    {
        var block = $"""
            [default]
            aws_access_key_id = {AccessKeyId}
            aws_secret_access_key = {SecretKey}
            aws_session_token = {SessionToken}
            region = us-east-1
            """;

        var redacted = Redactor.Redact(block);

        AssertNoSecrets(redacted);
        Assert.Contains("region = us-east-1", redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void Authorization_headers_are_masked()
    {
        var bearer = Redactor.Redact("Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJ4In0.c2lnbmF0dXJl");
        var sigv4 = Redactor.Redact(
            $"Authorization: AWS4-HMAC-SHA256 Credential={AccessKeyId}/20261204/us-east-1/dsql/aws4_request, SignedHeaders=host;x-amz-date, Signature={Signature}");

        Assert.Equal("Authorization: Bearer [REDACTED]", bearer);
        AssertNoSecrets(sigv4);
        Assert.Contains("SignedHeaders=host", sigv4, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Connected to abcdefghijklmnopqrstuvwxyz.dsql.us-east-1.on.aws as admin")]
    [InlineData("Assumed arn:aws:iam::123456789012:role/StoatReader via profile prod-sso")]
    [InlineData("arn:aws:dsql:us-east-1:123456789012:cluster/abcdefghijklmnopqrstuvwxyz")]
    [InlineData("Token expires 2026-12-04T13:20:09.0000000+00:00; lifetime 00:15:00")]
    [InlineData("AuthToken(expires 2026-12-04T13:20:09.0000000+00:00)")]
    [InlineData("SQLSTATE 40001: change conflicts with another transaction, retry")]
    [InlineData("Missing permission dsql:DbConnectAdmin for role admin")]
    [InlineData("The key column is id; AKIA alone is fine; tokenLifetime=900")]
    [InlineData("")]
    public void Ordinary_text_is_unchanged(string input)
    {
        Assert.Equal(input, Redactor.Redact(input));
    }

    [Fact]
    public void Null_becomes_empty()
    {
        Assert.Equal(string.Empty, Redactor.Redact(null));
    }

    [Theory]
    [InlineData("ALTER ROLE r PASSWORD E'it\\'s secret' VALID UNTIL 'x'", "ALTER ROLE r PASSWORD '[REDACTED]' VALID UNTIL 'x'")]
    [InlineData("ALTER ROLE r PASSWORD e'a\\\\b'", "ALTER ROLE r PASSWORD '[REDACTED]'")]
    [InlineData("CREATE ROLE r PASSWORD $$se'cret$$", "CREATE ROLE r PASSWORD '[REDACTED]'")]
    [InlineData("CREATE ROLE r PASSWORD $p$a $$ b$p$ LOGIN", "CREATE ROLE r PASSWORD '[REDACTED]' LOGIN")]
    public void Escape_and_dollar_quoted_sql_passwords_are_masked(string input, string expected) =>
        Assert.Equal(expected, Redactor.Redact(input));

    [Fact]
    public void Additional_secret_vectors_are_masked()
    {
        Assert.Equal(
            "CREATE ROLE r WITH PASSWORD '[REDACTED]'",
            Redactor.Redact("CREATE ROLE r WITH PASSWORD 'super''secret'"));
        Assert.Contains(
            "X-Amz-Security-Token: [REDACTED]",
            Redactor.Redact($"X-Amz-Security-Token: {SessionToken}"),
            StringComparison.Ordinal);
        Assert.Contains(
            "X-Amz-Signature%3D[REDACTED]",
            Redactor.Redact($"https://host/?X-Amz-Signature%3D{Signature}&foo=bar"),
            StringComparison.Ordinal);
        Assert.Equal(
            "postgres://admin:[REDACTED]@db.example.com:5432/postgres",
            Redactor.Redact("postgres://admin:SuperSecret@db.example.com:5432/postgres"));
        Assert.Equal(
            "Host=x;Password=[REDACTED];Database=postgres",
            Redactor.Redact("Host=x;Password=abc&def,ghi;Database=postgres"));
        Assert.Equal(
            "{\"password\":[REDACTED]}",
            Redactor.Redact("{\"password\":\"abc\\\"def\"}"));
        Assert.Equal(
            "{\\\"password\\\":[REDACTED]}",
            Redactor.Redact("{\\\"password\\\":\\\"secret\\\"}"));
        Assert.Equal(
            "Authorization: Basic [REDACTED]",
            Redactor.Redact("Authorization: Basic dXNlcjpwYXNz"));
        Assert.Equal(
            "[REDACTED]",
            Redactor.Redact("-----BEGIN RSA PRIVATE KEY-----\nMIIEowIBAAKCAQEA\n-----END RSA PRIVATE KEY-----"));
        Assert.Equal("key ABIA[REDACTED]", Redactor.Redact("key ABIAIOSFODNN7EXAMPLE"));
    }

    private static void AssertNoSecrets(string redacted)
    {
        Assert.DoesNotContain("IOSFODNN7", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("Z3EXAMPLEKEY0001", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("bPxRfiCY", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("IQoJb3JpZ2lu", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain(Signature, redacted, StringComparison.Ordinal);
    }
}
