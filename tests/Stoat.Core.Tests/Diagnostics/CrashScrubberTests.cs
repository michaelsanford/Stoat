using Stoat.Core.Diagnostics;

namespace Stoat.Core.Tests.Diagnostics;

public sealed class CrashScrubberTests
{
    private const string Home = "C:\\Users\\alex";

    [Theory]
    [InlineData("Connect failed for kfabtwlpgqi2nnpfzrd7xmr4ma.dsql.ca-central-1.on.aws", "Connect failed for [host]")]
    [InlineData("Endpoint dsql.ca-central-1.amazonaws.com refused", "Endpoint [host] refused")]
    [InlineData("Role arn:aws:iam::111122223333:role/acme-admin denied", "Role [arn] denied")]
    [InlineData("Cluster arn:aws:dsql:ca-central-1:111122223333:cluster/abc, again", "Cluster [arn], again")]
    [InlineData("Account 111122223333 is suspended", "Account [account] is suspended")]
    [InlineData("Phone 1111222233334 is not an account", "Phone 1111222233334 is not an account")]
    [InlineData("Mail alex.doe+dsql@acme.example for help", "Mail [email] for help")]
    [InlineData("Fetch https://acme.example/path?token=abc failed", "Fetch [url] failed")]
    [InlineData("Host=abc.dsql.ca-central-1.on.aws;Username=admin;Password=hunter2", "Host=[REDACTED];Username=[REDACTED];Password=[REDACTED]")]
    [InlineData("Unknown profile acme-prod in config", "Unknown profile [profile] in config")]
    [InlineData("profile: acme-staging", "profile: [profile]")]
    [InlineData("Value 'DROP TABLE orders' is invalid", "Value '[value]' is invalid")]
    [InlineData("Column \"credit_card\" = \"4111 1111 1111 1111\"", "Column \"[value]\" = \"[value]\"")]
    [InlineData("Saw `select * from users`", "Saw `[value]`")]
    [InlineData("Unable to cast object of type 'System.String' to type 'System.Int32'.", "Unable to cast object of type 'System.String' to type 'System.Int32'.")]
    [InlineData("Type 'Stoat.App.ViewModels.QueryTabViewModel' is gone", "Type 'Stoat.App.ViewModels.QueryTabViewModel' is gone")]
    [InlineData("Type 'acme.secret' looks like a type but is not allowed", "Type '[value]' looks like a type but is not allowed")]
    [InlineData("key AKIAIOSFODNN7EXAMPLE used", "key AKIA[REDACTED] used")]
    [InlineData("aws_session_token = IQoJb3JpZ2luX2VjEXAMPLE", "aws_session_token = [REDACTED]")]
    [InlineData("Bearer eyJhbGciOiJIUzI1NiJ9.e30.abc", "Bearer [REDACTED]")]
    [InlineData("line one\r\n\tline two", "line one line two")]
    public void Masks_sensitive_values(string input, string expected) =>
        Assert.Equal(expected, CrashScrubber.Scrub(input, Home));

    [Theory]
    [InlineData("Could not find C:\\Users\\alex\\AppData\\Roaming\\Stoat\\x.json", "Could not find ~\\AppData\\Roaming\\Stoat\\x.json")]
    [InlineData("Could not find C:/Users/alex/.aws/config", "Could not find ~/.aws/config")]
    public void Home_folder_becomes_tilde(string input, string expected) =>
        Assert.Equal(expected, CrashScrubber.Scrub(input, Home));

    [Fact]
    public void Long_text_is_capped_without_splitting_a_surrogate_pair()
    {
        var input = new string('a', CrashScrubber.MaxMessageLength - 4) + "\U0001F600\U0001F600\U0001F600";
        var result = CrashScrubber.Scrub(input, null);

        Assert.True(result.Length <= CrashScrubber.MaxMessageLength);
        Assert.EndsWith("...", result, StringComparison.Ordinal);
        Assert.False(char.IsHighSurrogate(result[^4]));
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    public void Empty_input_gives_empty_output(string? input, string expected) =>
        Assert.Equal(expected, CrashScrubber.Scrub(input, Home));

    [Fact]
    public void Messages_of_unlisted_types_are_dropped()
    {
        Assert.Null(CrashScrubber.SafeMessage(new InvalidDataException("SELECT secret FROM vault"), Home));
        Assert.Null(CrashScrubber.SafeMessage(new IOException("C:\\acme\\orders.csv"), Home));
        Assert.Null(CrashScrubber.SafeMessage(new PostgresException("Key (id)=(42) exists"), Home));
    }

    [Fact]
    public void Subclasses_of_listed_types_are_dropped() =>
        Assert.Null(CrashScrubber.SafeMessage(new CustomInvalidOperation("row value 42"), Home));

    [Fact]
    public void Listed_framework_messages_are_kept_and_masked()
    {
        Assert.Equal("Call from invalid thread", CrashScrubber.SafeMessage(new InvalidOperationException("Call from invalid thread"), Home));
        Assert.Equal(
            "The given key '[value]' was not present in the dictionary.",
            CrashScrubber.SafeMessage(new KeyNotFoundException("The given key 'acme-prod' was not present in the dictionary."), Home));
    }

    [Fact]
    public void Argument_exceptions_give_only_the_parameter_name()
    {
        var ex = new ArgumentOutOfRangeException("pageSize", "secret-value-99", "Out of range");
        var message = CrashScrubber.SafeMessage(ex, Home);

        Assert.Equal("Parameter: pageSize", message);
        Assert.Null(CrashScrubber.SafeMessage(new ArgumentException("bad", "not an identifier!"), Home));
    }

    [Theory]
    [InlineData("42P01", "42P01")]
    [InlineData("dsql:DbConnectAdmin", "dsql:DbConnectAdmin")]
    [InlineData("AccessDeniedException", "AccessDeniedException")]
    [InlineData("has space", null)]
    [InlineData("42P01\n", null)]
    [InlineData("Key (id)=(1)", null)]
    [InlineData(null, null)]
    public void Codes_must_look_like_codes(string? code, string? expected) =>
        Assert.Equal(expected, CrashScrubber.SafeCode(code));

    [Fact]
    public void Contractions_and_multiline_quotes_are_scrubbed_safely()
    {
        Assert.Equal(
            "Can't find '[value]' in table",
            CrashScrubber.Scrub("Can't find 'secret_table' in table", Home));
        Assert.Equal(
            "Query '[value]' failed",
            CrashScrubber.Scrub("Query 'SELECT\n  secret\nFROM users' failed", Home));
    }

    private sealed class CustomInvalidOperation(string message) : InvalidOperationException(message);
}

/// <summary>Named like Npgsql's, to prove matching never depends on the type name.</summary>
internal sealed class PostgresException(string message) : Exception(message)
{
    public string Detail { get; } = "Failing row contains (42, secret@acme.example, 4111111111111111).";
}
