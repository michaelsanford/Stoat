using Stoat.Core.Connections;

namespace Stoat.Core.Tests.Connections;

public sealed class ConnectionValidatorTests
{
    private static readonly ConnectionProfile Valid =
        ConnectionProfile.CreateDefault(EnvironmentKind.Prod, "prod-sso", "us-east-1", "abcdefghijklmnopqrstuvwxyz", "Orders PROD");

    [Fact]
    public void Valid_connection_has_no_errors()
    {
        Assert.Empty(ConnectionValidator.Validate(Valid, [Valid], ["prod-sso", "dev"]));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Name_is_required(string name)
    {
        AssertSingle(Valid with { Name = name }, nameof(ConnectionProfile.Name), "Name is required");
    }

    [Theory]
    [InlineData("orders prod")]
    [InlineData("  ORDERS PROD ")]
    public void Name_must_be_unique_ignoring_case(string name)
    {
        var other = Valid with { Id = Guid.NewGuid() };

        var errors = ConnectionValidator.Validate(Valid with { Name = name }, [other]);

        Assert.Equal([new FieldError(nameof(ConnectionProfile.Name), "Name is already used by another connection")], errors);
    }

    [Fact]
    public void Editing_a_connection_does_not_conflict_with_itself()
    {
        Assert.Empty(ConnectionValidator.Validate(Valid with { Name = "orders prod" }, [Valid]));
    }

    [Fact]
    public void Aws_profile_is_required()
    {
        AssertSingle(Valid with { AwsProfile = " " }, nameof(ConnectionProfile.AwsProfile), "AWS profile is required");
    }

    [Fact]
    public void Aws_profile_must_exist_when_profiles_are_supplied()
    {
        var errors = ConnectionValidator.Validate(Valid with { AwsProfile = "Prod-SSO" }, [], ["prod-sso"]);

        Assert.Equal([new FieldError(nameof(ConnectionProfile.AwsProfile), "No AWS profile named Prod-SSO")], errors);
        Assert.Empty(ConnectionValidator.Validate(Valid with { AwsProfile = "anything" }, []));
    }

    [Theory]
    [InlineData("us-east-1")]
    [InlineData("eu-west-2")]
    [InlineData("ap-southeast-2")]
    [InlineData("us-gov-west-1")]
    [InlineData("il-central-1")]
    public void Well_formed_regions_pass(string region)
    {
        Assert.Empty(ConnectionValidator.Validate(Valid with { Region = region }, []));
    }

    [Theory]
    [InlineData("US-EAST-1")]
    [InlineData("us-east")]
    [InlineData("useast1")]
    [InlineData("us east 1")]
    [InlineData("us-east-1.")]
    public void Malformed_regions_fail(string region)
    {
        AssertSingle(Valid with { Region = region }, nameof(ConnectionProfile.Region), "Region must look like ca-central-1");
    }

    [Fact]
    public void Region_is_required()
    {
        AssertSingle(Valid with { Region = "" }, nameof(ConnectionProfile.Region), "Region is required");
    }

    [Theory]
    [InlineData("abcdefghijklmnopqrstuvwxyz")]
    [InlineData("4iabtwnq6fdsagzwnqq3bulxxq")]
    [InlineData("my-cluster-1")]
    public void Well_formed_cluster_ids_pass(string id)
    {
        Assert.Empty(ConnectionValidator.Validate(Valid with { ClusterId = id }, []));
    }

    [Theory]
    [InlineData("ABCDEF")]
    [InlineData("abc def")]
    [InlineData("abc.def")]
    [InlineData("-abc")]
    [InlineData("abc-")]
    [InlineData("abc_def")]
    public void Malformed_cluster_ids_fail(string id)
    {
        AssertSingle(Valid with { ClusterId = id }, nameof(ConnectionProfile.ClusterId), "Cluster ID must use lowercase letters, digits and hyphens");
    }

    [Fact]
    public void Cluster_id_is_required()
    {
        AssertSingle(Valid with { ClusterId = "" }, nameof(ConnectionProfile.ClusterId), "Cluster ID is required");
    }

    [Theory]
    [InlineData("https://abc.dsql.us-east-1.on.aws")]
    [InlineData("abc.dsql.us-east-1.on.aws:5432")]
    [InlineData("abc .on.aws")]
    public void Endpoint_must_be_a_bare_host(string endpoint)
    {
        AssertSingle(Valid with { Endpoint = endpoint }, nameof(ConnectionProfile.Endpoint), "Endpoint must be a host name, without scheme or port");
    }

    [Theory]
    [InlineData("abc.dsql.us-west-2.on.aws")]
    [InlineData("db.example.com")]
    public void Endpoint_must_be_a_dsql_host_in_the_region(string endpoint)
    {
        AssertSingle(Valid with { Endpoint = endpoint }, nameof(ConnectionProfile.Endpoint), "Endpoint must be an Aurora DSQL host in us-east-1, such as id.dsql.us-east-1.on.aws");
    }

    [Fact]
    public void Derived_style_endpoint_passes()
    {
        Assert.Empty(ConnectionValidator.Validate(Valid with { Endpoint = Valid.Host }, []));
    }

    [Theory]
    [InlineData("app_reader")]
    [InlineData("_svc")]
    [InlineData("Reporting$1")]
    public void Custom_role_accepts_postgres_identifiers(string role)
    {
        Assert.Empty(ConnectionValidator.Validate(Valid with { RoleKind = DbRoleKind.Custom, CustomRole = role }, []));
    }

    [Theory]
    [InlineData(null, "Role is required for a custom role")]
    [InlineData(" ", "Role is required for a custom role")]
    [InlineData("admin", "Choose the admin option to connect as admin")]
    [InlineData("ADMIN", "Choose the admin option to connect as admin")]
    [InlineData("1reader", "Role must be a PostgreSQL identifier: letters, digits, _ or $, starting with a letter or _")]
    [InlineData("app-reader", "Role must be a PostgreSQL identifier: letters, digits, _ or $, starting with a letter or _")]
    [InlineData("pg_monitor", "Role names starting with pg_ are reserved")]
    public void Custom_role_errors(string? role, string message)
    {
        AssertSingle(Valid with { RoleKind = DbRoleKind.Custom, CustomRole = role }, nameof(ConnectionProfile.CustomRole), message);
    }

    [Fact]
    public void Custom_role_longer_than_63_characters_fails()
    {
        var errors = ConnectionValidator.Validate(Valid with { RoleKind = DbRoleKind.Custom, CustomRole = new string('r', 64) }, []);

        Assert.Equal(nameof(ConnectionProfile.CustomRole), Assert.Single(errors).Field);
    }

    [Fact]
    public void Custom_role_is_ignored_for_admin()
    {
        Assert.Empty(ConnectionValidator.Validate(Valid with { RoleKind = DbRoleKind.Admin, CustomRole = "not valid!" }, []));
    }

    [Fact]
    public void Token_lifetime_bounds()
    {
        AssertSingle(Valid with { TokenLifetime = TimeSpan.FromSeconds(59) }, nameof(ConnectionProfile.TokenLifetime), "Token lifetime must be at least 1 minute");
        AssertSingle(Valid with { TokenLifetime = ConnectionProfile.MaxTokenLifetime + TimeSpan.FromSeconds(1) }, nameof(ConnectionProfile.TokenLifetime), "Token lifetime must be at most 7 days");
        Assert.Empty(ConnectionValidator.Validate(Valid with { TokenLifetime = TimeSpan.FromMinutes(1) }, []));
        Assert.Empty(ConnectionValidator.Validate(Valid with { TokenLifetime = ConnectionProfile.MaxTokenLifetime }, []));
    }

    [Fact]
    public void Errors_are_reported_for_every_field_in_form_order()
    {
        var empty = Valid with { Name = "", AwsProfile = "", Region = "", ClusterId = "", RoleKind = DbRoleKind.Custom, CustomRole = null, TokenLifetime = TimeSpan.Zero };

        var fields = ConnectionValidator.Validate(empty, []).Select(e => e.Field);

        Assert.Equal(
            [
                nameof(ConnectionProfile.Name),
                nameof(ConnectionProfile.AwsProfile),
                nameof(ConnectionProfile.Region),
                nameof(ConnectionProfile.ClusterId),
                nameof(ConnectionProfile.CustomRole),
                nameof(ConnectionProfile.TokenLifetime),
            ],
            fields);
    }

    [Fact]
    public void Messages_follow_the_voice_rules()
    {
        var empty = Valid with { Name = "", AwsProfile = "", Region = "x", ClusterId = "X", Endpoint = "a b", RoleKind = DbRoleKind.Custom, CustomRole = "admin", TokenLifetime = TimeSpan.Zero };

        foreach (var error in ConnectionValidator.Validate(empty, []))
        {
            Assert.DoesNotContain('—', error.Message);
            Assert.False(error.Message.EndsWith('.'), error.Message);
            Assert.True(char.IsUpper(error.Message[0]), error.Message);
        }
    }

    [Theory]
    [InlineData("us-east-1\n", nameof(ConnectionProfile.Region))]
    [InlineData("localhost", nameof(ConnectionProfile.Endpoint))]
    [InlineData("127.0.0.1", nameof(ConnectionProfile.Endpoint))]
    [InlineData("evil.example.com\n", nameof(ConnectionProfile.Endpoint))]
    [InlineData("bad\nname", nameof(ConnectionProfile.Name))]
    [InlineData("bad\nprofile", nameof(ConnectionProfile.AwsProfile))]
    public void Control_chars_trailing_newlines_and_single_label_hosts_fail(string value, string field)
    {
        var conn = field switch
        {
            nameof(ConnectionProfile.Region) => Valid with { Region = value },
            nameof(ConnectionProfile.Endpoint) => Valid with { Endpoint = value },
            nameof(ConnectionProfile.Name) => Valid with { Name = value },
            _ => Valid with { AwsProfile = value },
        };
        var errors = ConnectionValidator.Validate(conn, []);
        Assert.Contains(errors, e => e.Field == field);
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("LOCALHOST")]
    [InlineData("app.localhost")]
    [InlineData("host.docker.internal")]
    [InlineData("gateway.docker.internal")]
    [InlineData("db.local")]
    [InlineData("127.0.0.1")]
    [InlineData("127.0.0.42")]
    [InlineData("10.0.0.5")]
    [InlineData("172.16.0.2")]
    [InlineData("172.31.255.254")]
    [InlineData("192.168.1.10")]
    [InlineData("::1")]
    [InlineData("fd00::1")]
    [InlineData("fc00::abcd")]
    [InlineData("::ffff:127.0.0.1")]
    public void Local_or_private_hosts_are_accepted(string host)
    {
        var local = ConnectionProfile.CreateLocalPostgres(EnvironmentKind.Dev, host, 5432, "appdb", "postgres", "Local PG");
        Assert.True(ConnectionValidator.IsLocalOrPrivateHost(host));
        Assert.Empty(ConnectionValidator.Validate(local, []));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("example.com")]
    [InlineData("db.rds.amazonaws.com")]
    [InlineData("abc.dsql.us-east-1.on.aws")]
    [InlineData("0.0.0.0")]
    [InlineData("169.254.169.254")]
    [InlineData("8.8.8.8")]
    [InlineData("172.15.255.255")]
    [InlineData("172.32.0.1")]
    [InlineData("::")]
    [InlineData("fe80::1")]
    [InlineData("2001:db8::1")]
    [InlineData("localhost:5432")]
    [InlineData("http://localhost")]
    [InlineData("127.1")]
    [InlineData("2130706433")]
    [InlineData("[::1]")]
    [InlineData("fe80::1%eth0")]
    [InlineData("localhost\n")]
    public void Non_local_or_unsafe_hosts_are_rejected_for_local_postgres(string host)
    {
        var local = ConnectionProfile.CreateLocalPostgres(EnvironmentKind.Dev, host, 5432, "appdb", "postgres", "Local PG");
        Assert.False(ConnectionValidator.IsLocalOrPrivateHost(host));
        Assert.Contains(ConnectionValidator.Validate(local, []), e => e.Field == nameof(ConnectionProfile.Endpoint));
    }

    [Fact]
    public void Local_postgres_validates_port_database_and_username()
    {
        var invalid = ConnectionProfile.CreateLocalPostgres(EnvironmentKind.Dev, "localhost", 0, "", "", "Local");
        var fields = ConnectionValidator.Validate(invalid, []).Select(e => e.Field).ToList();
        Assert.Equal([nameof(ConnectionProfile.Port), nameof(ConnectionProfile.Database), nameof(ConnectionProfile.Username)], fields);

        var highPort = ConnectionProfile.CreateLocalPostgres(EnvironmentKind.Dev, "localhost", 65536, "appdb", "postgres", "Local");
        AssertSingle(highPort, nameof(ConnectionProfile.Port), "Port must be between 1 and 65535");

        var longDb = ConnectionProfile.CreateLocalPostgres(EnvironmentKind.Dev, "localhost", 5432, new string('d', 64), "postgres", "Local");
        AssertSingle(longDb, nameof(ConnectionProfile.Database), "Database must be at most 63 bytes with no control characters");

        var longUser = ConnectionProfile.CreateLocalPostgres(EnvironmentKind.Dev, "localhost", 5432, "appdb", new string('u', 64), "Local");
        AssertSingle(longUser, nameof(ConnectionProfile.Username), "Username must be at most 63 bytes with no control characters");
    }

    private static void AssertSingle(ConnectionProfile connection, string field, string message) =>
        Assert.Equal([new FieldError(field, message)], ConnectionValidator.Validate(connection, []));
}
