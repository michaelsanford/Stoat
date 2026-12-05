using Stoat.Core.Aws;

namespace Stoat.Core.Tests.Aws;

public sealed class AwsConfigParserTests
{
    private const string ConfigPath = "/home/test/.aws/config";
    private const string CredentialsPath = "/home/test/.aws/credentials";

    private const string FakeKeyId = "AKIAFAKEKEYID0000001";
    private const string FakeSecret = "fakeSecretValue/ShouldNeverAppear+0000";
    private const string FakeToken = "fakeSessionTokenShouldNeverAppear0000";

    private static AwsConfigSnapshot Parse(string? config, string? credentials = null) =>
        AwsConfigParser.Parse(config, credentials, ConfigPath, CredentialsPath);

    private static AwsProfile Profile(AwsConfigSnapshot snapshot, string name) =>
        snapshot.Find(name) ?? throw new InvalidOperationException($"Profile '{name}' not found.");

    private static IEnumerable<ConfigDiagnostic> Warnings(AwsConfigSnapshot snapshot) =>
        snapshot.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Warning);

    [Fact]
    public void Missing_files_yield_empty_snapshot_with_paths()
    {
        var snapshot = Parse(null, null);

        Assert.Empty(snapshot.Profiles);
        Assert.Empty(snapshot.SsoSessions);
        Assert.Empty(snapshot.Diagnostics);
        Assert.Equal(ConfigPath, snapshot.ConfigFilePath);
        Assert.Equal(CredentialsPath, snapshot.CredentialsFilePath);
    }

    [Fact]
    public void Config_default_and_named_profiles()
    {
        var snapshot = Parse("""
            [default]
            region = us-east-1
            [profile dev]
            region = ca-central-1
            """);

        Assert.Equal(["default", "dev"], snapshot.Profiles.Select(p => p.Name));
        Assert.Equal("us-east-1", Profile(snapshot, "default").Region);
        Assert.Equal("ca-central-1", Profile(snapshot, "dev").Region);
        Assert.All(snapshot.Profiles, p => Assert.True(p.InConfigFile));
        Assert.All(snapshot.Profiles, p => Assert.False(p.InCredentialsFile));
        Assert.All(snapshot.Profiles, p => Assert.Equal(AuthKind.Unknown, p.Auth));
    }

    [Fact]
    public void Profile_prefix_tolerates_extra_whitespace_and_quotes()
    {
        var snapshot = Parse("[profile   spaced]\nregion = a\n[profile \"quoted\"]\nregion = b");

        Assert.Equal("a", Profile(snapshot, "spaced").Region);
        Assert.Equal("b", Profile(snapshot, "quoted").Region);
    }

    [Fact]
    public void Profile_name_with_whitespace_is_rejected()
    {
        var snapshot = Parse("[profile two words]\nregion = a\n[profile]\nregion = b");

        Assert.Empty(snapshot.Profiles);
        Assert.Equal([1, 3], Warnings(snapshot).Select(d => d.Line));
    }

    [Fact]
    public void Config_section_without_profile_prefix_is_ignored_with_info()
    {
        var snapshot = Parse("[dev]\nregion = a\n[plugins]\nx = y\n[preview]\ny = z");

        Assert.Empty(snapshot.Profiles);
        var info = Assert.Single(snapshot.Diagnostics);
        Assert.Equal(DiagnosticSeverity.Info, info.Severity);
        Assert.Equal(1, info.Line);
        Assert.Equal(ConfigPath, info.File);
    }

    [Fact]
    public void Services_sections_are_ignored()
    {
        var snapshot = Parse("""
            [services my-services]
            dynamodb =
              endpoint_url = http://localhost:8000
            [profile dev]
            services = my-services
            """);

        Assert.Equal(["dev"], snapshot.Profiles.Select(p => p.Name));
        Assert.Empty(snapshot.Diagnostics);
    }

    [Fact]
    public void Profile_default_wins_over_default_regardless_of_order()
    {
        var snapshot = Parse("""
            [profile default]
            region = from-profile-default
            [default]
            region = from-default
            output = json
            """);

        var profile = Assert.Single(snapshot.Profiles);
        Assert.Equal("default", profile.Name);
        Assert.Equal("from-profile-default", profile.Region);
    }

    [Fact]
    public void Duplicate_profile_sections_merge()
    {
        var snapshot = Parse("[profile a]\nregion = one\n[profile a]\nregion = two\nsso_session = s");

        var a = Assert.Single(snapshot.Profiles);
        Assert.Equal("two", a.Region);
        Assert.Equal("s", a.SsoSessionName);
    }

    [Fact]
    public void Credentials_file_uses_bare_names()
    {
        var snapshot = Parse(null, $"""
            [default]
            aws_access_key_id = {FakeKeyId}
            [ci]
            region = eu-west-1
            [profile wrong]
            region = x
            """);

        Assert.Equal(["default", "ci"], snapshot.Profiles.Select(p => p.Name));
        Assert.True(Profile(snapshot, "ci").InCredentialsFile);
        Assert.False(Profile(snapshot, "ci").InConfigFile);
        var warning = Assert.Single(Warnings(snapshot));
        Assert.Equal(CredentialsPath, warning.File);
        Assert.Equal(5, warning.Line);
    }

    [Fact]
    public void Credentials_values_override_config_for_same_profile()
    {
        var snapshot = Parse(
            "[profile shared]\nregion = from-config\noutput = json\nrole_arn = arn:aws:iam::111111111111:role/a\nsource_profile = base\n[profile base]\nregion = r",
            "[shared]\nregion = from-credentials\n[base]\naws_access_key_id = x");

        var shared = Profile(snapshot, "shared");
        Assert.Equal("from-credentials", shared.Region);
        Assert.True(shared.InConfigFile);
        Assert.True(shared.InCredentialsFile);
        Assert.Equal(AuthKind.Role, shared.Auth);
        Assert.True(Profile(snapshot, "base").HasStaticKeys);
        Assert.Equal(AuthKind.Keys, Profile(snapshot, "base").Auth);
    }

    [Fact]
    public void Ordering_is_default_first_then_alphabetical_ignoring_case()
    {
        var snapshot = Parse("""
            [profile zeta]
            [profile Alpha]
            [profile beta]
            [default]
            [profile alpha]
            """);

        Assert.Equal(["default", "Alpha", "alpha", "beta", "zeta"], snapshot.Profiles.Select(p => p.Name));
    }

    [Fact]
    public void Static_keys_classify_as_keys()
    {
        var snapshot = Parse(null, $"[default]\naws_access_key_id = {FakeKeyId}\naws_secret_access_key = {FakeSecret}");

        var profile = Profile(snapshot, "default");
        Assert.Equal(AuthKind.Keys, profile.Auth);
        Assert.True(profile.HasStaticKeys);
    }

    [Fact]
    public void Secret_key_without_key_id_does_not_count_as_static_keys()
    {
        var snapshot = Parse(null, $"[default]\naws_secret_access_key = {FakeSecret}");

        Assert.False(Profile(snapshot, "default").HasStaticKeys);
        Assert.Equal(AuthKind.Unknown, Profile(snapshot, "default").Auth);
    }

    [Fact]
    public void Empty_key_id_does_not_count_as_static_keys()
    {
        var snapshot = Parse(null, "[default]\naws_access_key_id =\n");

        Assert.False(Profile(snapshot, "default").HasStaticKeys);
    }

    [Fact]
    public void Credential_process_classifies_as_process()
    {
        var snapshot = Parse("[profile p]\ncredential_process = /usr/bin/creds --profile p\nregion = us-west-2");

        Assert.Equal(AuthKind.Process, Profile(snapshot, "p").Auth);
    }

    [Fact]
    public void Role_with_source_profile()
    {
        var snapshot = Parse("""
            [profile base]
            region = us-east-1
            [profile admin]
            role_arn = arn:aws:iam::123456789012:role/OrgAdmin
            source_profile = base
            region = ca-central-1
            """);

        var admin = Profile(snapshot, "admin");
        Assert.Equal(AuthKind.Role, admin.Auth);
        Assert.Equal("123456789012", admin.AccountId);
        Assert.Equal("OrgAdmin", admin.RoleName);
        Assert.Equal("arn:aws:iam::123456789012:role/OrgAdmin", admin.RoleArn);
        Assert.Equal("base", admin.SourceProfile);
        Assert.Empty(snapshot.Diagnostics);
    }

    [Fact]
    public void Role_with_credential_source()
    {
        var snapshot = Parse("[profile ec2]\nrole_arn = arn:aws:iam::123456789012:role/r\ncredential_source = Ec2InstanceMetadata");

        var profile = Profile(snapshot, "ec2");
        Assert.Equal(AuthKind.Role, profile.Auth);
        Assert.Equal("Ec2InstanceMetadata", profile.CredentialSource);
        Assert.Empty(snapshot.Diagnostics);
    }

    [Fact]
    public void Role_without_any_source_is_still_role_with_warning()
    {
        var snapshot = Parse("[profile r]\nregion = a\nrole_arn = arn:aws:iam::123456789012:role/r");

        Assert.Equal(AuthKind.Role, Profile(snapshot, "r").Auth);
        Assert.Equal(3, Assert.Single(Warnings(snapshot)).Line);
    }

    [Fact]
    public void Role_with_both_sources_is_warned()
    {
        var snapshot = Parse("""
            [profile base]
            [profile r]
            role_arn = arn:aws:iam::123456789012:role/r
            source_profile = base
            credential_source = Environment
            """);

        Assert.Equal(5, Assert.Single(Warnings(snapshot)).Line);
    }

    [Fact]
    public void Web_identity_classifies_as_web_identity()
    {
        var snapshot = Parse("""
            [profile wi]
            role_arn = arn:aws:iam::123456789012:role/ci/deploy/Runner
            web_identity_token_file = /var/run/token
            """);

        var profile = Profile(snapshot, "wi");
        Assert.Equal(AuthKind.WebIdentity, profile.Auth);
        Assert.Equal("123456789012", profile.AccountId);
        Assert.Equal("Runner", profile.RoleName);
        Assert.Empty(snapshot.Diagnostics);
    }

    [Fact]
    public void Web_identity_token_without_role_arn_is_not_web_identity()
    {
        var snapshot = Parse("[profile x]\nweb_identity_token_file = /t");

        Assert.Equal(AuthKind.Unknown, Profile(snapshot, "x").Auth);
    }

    [Fact]
    public void Precedence_role_over_sso_process_and_keys()
    {
        var snapshot = Parse(
            """
            [profile base]
            [profile all]
            role_arn = arn:aws:iam::123456789012:role/r
            source_profile = base
            sso_session = s
            credential_process = tool
            [sso-session s]
            sso_start_url = https://example.awsapps.com/start
            sso_region = us-east-1
            """,
            $"[all]\naws_access_key_id = {FakeKeyId}");

        var all = Profile(snapshot, "all");
        Assert.Equal(AuthKind.Role, all.Auth);
        Assert.True(all.HasStaticKeys);
    }

    [Fact]
    public void Precedence_sso_over_process_and_keys()
    {
        var snapshot = Parse(
            "[profile p]\nsso_start_url = https://example.awsapps.com/start\nsso_region = us-east-1\nsso_account_id = 111111111111\nsso_role_name = R\ncredential_process = tool",
            $"[p]\naws_access_key_id = {FakeKeyId}");

        Assert.Equal(AuthKind.Sso, Profile(snapshot, "p").Auth);
    }

    [Fact]
    public void Precedence_process_over_keys()
    {
        var snapshot = Parse("[profile p]\ncredential_process = tool", $"[p]\naws_access_key_id = {FakeKeyId}");

        Assert.Equal(AuthKind.Process, Profile(snapshot, "p").Auth);
        Assert.True(Profile(snapshot, "p").HasStaticKeys);
    }

    [Fact]
    public void Sso_session_reference_is_resolved()
    {
        var snapshot = Parse("""
            [profile dev]
            sso_session = corp
            sso_account_id = 111122223333
            sso_role_name = DeveloperAccess
            region = ca-central-1

            [sso-session corp]
            sso_start_url = https://corp.awsapps.com/start
            sso_region = us-east-1
            sso_registration_scopes = sso:account:access
            """);

        var dev = Profile(snapshot, "dev");
        Assert.Equal(AuthKind.Sso, dev.Auth);
        Assert.Equal("corp", dev.SsoSessionName);
        Assert.Equal("https://corp.awsapps.com/start", dev.SsoStartUrl);
        Assert.Equal("us-east-1", dev.SsoRegion);
        Assert.Equal("111122223333", dev.AccountId);
        Assert.Equal("DeveloperAccess", dev.RoleName);
        Assert.Equal("ca-central-1", dev.Region);

        var session = Assert.Single(snapshot.SsoSessions).Value;
        Assert.Equal(new SsoSession("corp", "https://corp.awsapps.com/start", "us-east-1", "sso:account:access"), session);
        Assert.Empty(snapshot.Diagnostics);
    }

    [Fact]
    public void Legacy_sso_start_url_form()
    {
        var snapshot = Parse("""
            [profile legacy]
            sso_start_url = https://legacy.awsapps.com/start
            sso_region = eu-west-1
            sso_account_id = 444455556666
            sso_role_name = ReadOnly
            """);

        var legacy = Profile(snapshot, "legacy");
        Assert.Equal(AuthKind.Sso, legacy.Auth);
        Assert.Null(legacy.SsoSessionName);
        Assert.Equal("https://legacy.awsapps.com/start", legacy.SsoStartUrl);
        Assert.Equal("eu-west-1", legacy.SsoRegion);
        Assert.Equal("444455556666", legacy.AccountId);
        Assert.Equal("ReadOnly", legacy.RoleName);
        Assert.Empty(snapshot.Diagnostics);
    }

    [Fact]
    public void Legacy_sso_without_region_is_warned()
    {
        var snapshot = Parse("[profile l]\nsso_start_url = https://x\nsso_account_id = 1\nsso_role_name = r");

        Assert.Equal(1, Assert.Single(Warnings(snapshot)).Line);
    }

    [Fact]
    public void Missing_sso_session_is_warned_on_the_reference_line()
    {
        var snapshot = Parse("""
            [profile dev]
            sso_account_id = 1
            sso_role_name = r
            sso_session = nowhere
            """);

        var dev = Profile(snapshot, "dev");
        Assert.Equal(AuthKind.Sso, dev.Auth);
        Assert.Null(dev.SsoStartUrl);
        var warning = Assert.Single(Warnings(snapshot));
        Assert.Equal(4, warning.Line);
        Assert.Equal(ConfigPath, warning.File);
        Assert.Contains("nowhere", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Sso_session_missing_start_url_or_region_is_warned()
    {
        var snapshot = Parse("[sso-session bare]\nsso_registration_scopes = x");

        Assert.Equal([1, 1], Warnings(snapshot).Select(d => d.Line));
        Assert.Null(snapshot.SsoSessions["bare"].StartUrl);
    }

    [Fact]
    public void Profile_start_url_conflicting_with_session_is_warned()
    {
        var snapshot = Parse("""
            [sso-session s]
            sso_start_url = https://a/start
            sso_region = us-east-1
            [profile p]
            sso_session = s
            sso_start_url = https://b/start
            sso_account_id = 1
            sso_role_name = r
            """);

        Assert.Equal("https://a/start", Profile(snapshot, "p").SsoStartUrl);
        Assert.Equal(6, Assert.Single(Warnings(snapshot)).Line);
    }

    [Theory]
    [InlineData("sso_role_name = r")]
    [InlineData("sso_account_id = 1")]
    [InlineData("region = x")]
    public void Sso_profile_missing_account_or_role_is_warned_on_header(string extra)
    {
        var snapshot = Parse($"""
            [sso-session s]
            sso_start_url = https://a
            sso_region = us-east-1

            [profile p]
            sso_session = s
            {extra}
            """);

        var warning = Assert.Single(Warnings(snapshot));
        Assert.Equal(5, warning.Line);
    }

    [Fact]
    public void Missing_source_profile_is_warned_on_its_line()
    {
        var snapshot = Parse("""
            [profile r]
            role_arn = arn:aws:iam::123456789012:role/r
            source_profile = ghost
            """);

        var warning = Assert.Single(Warnings(snapshot));
        Assert.Equal(3, warning.Line);
        Assert.Contains("ghost", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Source_profile_in_credentials_file_satisfies_reference()
    {
        var snapshot = Parse(
            "[profile r]\nrole_arn = arn:aws:iam::123456789012:role/r\nsource_profile = base",
            $"[base]\naws_access_key_id = {FakeKeyId}");

        Assert.Empty(snapshot.Diagnostics);
    }

    [Fact]
    public void Source_profile_cycle_is_warned_for_each_member()
    {
        var snapshot = Parse("""
            [profile a]
            role_arn = arn:aws:iam::123456789012:role/a
            source_profile = b
            [profile b]
            role_arn = arn:aws:iam::123456789012:role/b
            source_profile = a
            """);

        var warnings = Warnings(snapshot).ToList();
        Assert.Equal(2, warnings.Count);
        Assert.Equal(3, warnings[0].Line);
        Assert.Contains("a -> b -> a", warnings[0].Message, StringComparison.Ordinal);
        Assert.Equal(6, warnings[1].Line);
        Assert.Contains("b -> a -> b", warnings[1].Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Longer_chain_ending_in_static_keys_is_fine()
    {
        var snapshot = Parse(
            """
            [profile a]
            role_arn = arn:aws:iam::123456789012:role/a
            source_profile = b
            [profile b]
            role_arn = arn:aws:iam::123456789012:role/b
            source_profile = c
            """,
            $"[c]\naws_access_key_id = {FakeKeyId}");

        Assert.Empty(snapshot.Diagnostics);
    }

    [Fact]
    public void Self_reference_with_static_keys_is_allowed()
    {
        var snapshot = Parse(
            "[profile self]\nrole_arn = arn:aws:iam::123456789012:role/s\nsource_profile = self",
            $"[self]\naws_access_key_id = {FakeKeyId}");

        Assert.Equal(AuthKind.Role, Profile(snapshot, "self").Auth);
        Assert.Empty(snapshot.Diagnostics);
    }

    [Fact]
    public void Self_reference_without_static_keys_is_a_cycle()
    {
        var snapshot = Parse("[profile self]\nrole_arn = arn:aws:iam::123456789012:role/s\nsource_profile = self");

        Assert.Contains("self -> self", Assert.Single(Warnings(snapshot)).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("arn:aws:iam::123456789012:role/Name", "123456789012", "Name")]
    [InlineData("arn:aws:iam::123456789012:role/path/to/Name", "123456789012", "Name")]
    [InlineData("arn:aws-cn:iam::123456789012:role/cn", "123456789012", "cn")]
    [InlineData("arn:aws-us-gov:iam::123456789012:role/gov", "123456789012", "gov")]
    public void Role_arn_parsing(string arn, string account, string role)
    {
        Assert.True(AwsConfigParser.TryParseRoleArn(arn, out var a, out var r));
        Assert.Equal(account, a);
        Assert.Equal(role, r);
    }

    [Theory]
    [InlineData("not-an-arn")]
    [InlineData("arn:aws:iam::123456789012:user/bob")]
    [InlineData("arn:aws:s3:::bucket")]
    [InlineData("arn:aws:iam::abc:role/x")]
    [InlineData("arn:aws:iam::123456789012:role/")]
    [InlineData("arn:aws:iam:::role/x")]
    public void Role_arn_parsing_rejects_other_arns(string arn)
    {
        Assert.False(AwsConfigParser.TryParseRoleArn(arn, out _, out _));
    }

    [Fact]
    public void Invalid_role_arn_keeps_role_kind_and_warns()
    {
        var snapshot = Parse("[profile base]\n[profile r]\nsource_profile = base\nrole_arn = arn:aws:iam::123456789012:user/bob");

        var r = Profile(snapshot, "r");
        Assert.Equal(AuthKind.Role, r.Auth);
        Assert.Null(r.AccountId);
        Assert.Null(r.RoleName);
        Assert.Equal(4, Assert.Single(Warnings(snapshot)).Line);
    }

    [Fact]
    public void Malformed_lines_become_warnings_with_file_and_line()
    {
        var snapshot = Parse("[default]\nregion = a\ngarbage\n", "[default]\n\n\nmore garbage");

        var warnings = Warnings(snapshot).ToList();
        Assert.Equal(2, warnings.Count);
        Assert.Equal((ConfigPath, 3), (warnings[0].File, warnings[0].Line));
        Assert.Equal((CredentialsPath, 4), (warnings[1].File, warnings[1].Line));
    }

    [Fact]
    public void Diagnostics_use_labels_when_paths_are_null()
    {
        var snapshot = AwsConfigParser.Parse("junk", "junk", null, null);

        Assert.Equal(["config", "credentials"], snapshot.Diagnostics.Select(d => d.File));
        Assert.Null(snapshot.ConfigFilePath);
    }

    [Fact]
    public void Secrets_never_appear_in_the_snapshot()
    {
        var config = $"""
            [default]
            region = us-east-1
            aws_access_key_id = {FakeKeyId}
            [profile weird]
            aws_secret_access_key = {FakeSecret} # inline
            role_arn = arn:aws:iam::123456789012:role/r
            [sso-session s]
            aws_session_token = {FakeToken}
            """;
        var credentials = $"""
            [default]
            aws_access_key_id = {FakeKeyId}
            aws_secret_access_key = {FakeSecret}
            aws_session_token = {FakeToken}
            [profile {FakeKeyId}]
            aws_secret_access_key = {FakeSecret}
            [ci]
            AWS_ACCESS_KEY_ID={FakeKeyId}
            Aws_Secret_Access_Key={FakeSecret};x
            garbage {FakeSecret}
            {FakeSecret}
            = {FakeToken}
            """;

        var snapshot = Parse(config, credentials);

        Assert.True(Profile(snapshot, "default").HasStaticKeys);
        Assert.True(Profile(snapshot, "ci").HasStaticKeys);
        var dump = string.Join(
            '\n',
            snapshot.Profiles.Select(p => p.ToString())
                .Concat(snapshot.Diagnostics.Select(d => d.ToString()))
                .Concat(snapshot.SsoSessions.Select(s => s.Key + "=" + s.Value)));
        Assert.NotEmpty(snapshot.Diagnostics);
        Assert.DoesNotContain(FakeSecret, dump, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeToken, dump, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeKeyId, dump, StringComparison.Ordinal);
        Assert.DoesNotContain("fakeSecret", dump, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Access_key_id_value_is_not_retained()
    {
        var snapshot = Parse(null, $"[k]\naws_access_key_id = {FakeKeyId}");

        Assert.DoesNotContain(FakeKeyId, Profile(snapshot, "k").ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Full_example_parses_without_diagnostics()
    {
        var snapshot = Parse(
            """
            # Company config
            [default]
            region = ca-central-1
            output = json
            cli_pager =

            [sso-session corp]
            sso_start_url = https://corp.awsapps.com/start
            sso_region = ca-central-1
            sso_registration_scopes = sso:account:access

            [profile prod-admin]
            sso_session = corp
            sso_account_id = 123456789012
            sso_role_name = AdministratorAccess
            region = us-east-1

            [profile staging]
            role_arn = arn:aws:iam::210987654321:role/Deployer
            source_profile = prod-admin
            region = us-east-2
            s3 =
              max_concurrent_requests = 20

            [profile tooling]
            credential_process = aws-vault exec tooling --json
            """,
            $"""
            [legacy-keys]
            aws_access_key_id = {FakeKeyId}
            aws_secret_access_key = {FakeSecret}
            """);

        Assert.Empty(snapshot.Diagnostics);
        Assert.Equal(["default", "legacy-keys", "prod-admin", "staging", "tooling"], snapshot.Profiles.Select(p => p.Name));
        Assert.Equal(
            [AuthKind.Unknown, AuthKind.Keys, AuthKind.Sso, AuthKind.Role, AuthKind.Process],
            snapshot.Profiles.Select(p => p.Auth));
    }
}
