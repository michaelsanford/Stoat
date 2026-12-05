using Stoat.Core.Aws;

namespace Stoat.Core.Tests.Aws;

public sealed class AwsConfigFilesTests
{
    private static readonly string Home = Path.Combine(Path.GetTempPath(), "stoat-home");

    private static AwsConfigFilePaths Resolve(Dictionary<string, string?> env) =>
        AwsConfigFiles.Resolve(name => env.GetValueOrDefault(name), () => Home);

    [Fact]
    public void Defaults_to_dot_aws_under_home()
    {
        var paths = Resolve([]);

        Assert.Equal(Path.Combine(Home, ".aws", "config"), paths.ConfigFile);
        Assert.Equal(Path.Combine(Home, ".aws", "credentials"), paths.CredentialsFile);
    }

    [Fact]
    public void Environment_variables_override_each_file()
    {
        var config = Path.Combine(Path.GetTempPath(), "custom", "cfg");
        var credentials = Path.Combine(Path.GetTempPath(), "custom", "creds");

        var paths = Resolve(new()
        {
            [AwsConfigFiles.ConfigFileVariable] = config,
            [AwsConfigFiles.CredentialsFileVariable] = credentials,
        });

        Assert.Equal(config, paths.ConfigFile);
        Assert.Equal(credentials, paths.CredentialsFile);
    }

    [Fact]
    public void Only_the_set_variable_is_overridden()
    {
        var config = Path.Combine(Path.GetTempPath(), "only-config");

        var paths = Resolve(new() { [AwsConfigFiles.ConfigFileVariable] = config });

        Assert.Equal(config, paths.ConfigFile);
        Assert.Equal(Path.Combine(Home, ".aws", "credentials"), paths.CredentialsFile);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Blank_variables_are_ignored(string value)
    {
        var paths = Resolve(new()
        {
            [AwsConfigFiles.ConfigFileVariable] = value,
            [AwsConfigFiles.CredentialsFileVariable] = value,
        });

        Assert.Equal(Path.Combine(Home, ".aws", "config"), paths.ConfigFile);
        Assert.Equal(Path.Combine(Home, ".aws", "credentials"), paths.CredentialsFile);
    }

    [Theory]
    [InlineData("~/aws/config")]
    [InlineData("~\\aws\\config")]
    public void Tilde_in_variable_is_expanded(string value)
    {
        var paths = Resolve(new() { [AwsConfigFiles.ConfigFileVariable] = value });

        Assert.Equal(Path.GetFullPath(Path.Combine(Home, "aws", "config")), Path.GetFullPath(paths.ConfigFile.Replace('\\', '/')));
    }

    [Fact]
    public void Expand_home_handles_bare_tilde_and_leaves_other_paths()
    {
        Assert.Equal(Home, AwsConfigFiles.ExpandHome("~", () => Home));
        Assert.Equal("~user/x", AwsConfigFiles.ExpandHome("~user/x", () => Home));
        Assert.Equal("/etc/aws", AwsConfigFiles.ExpandHome("/etc/aws", () => Home));
        Assert.Equal("a~/b", AwsConfigFiles.ExpandHome("a~/b", () => Home));
    }

    [Fact]
    public void Resolve_returns_full_paths()
    {
        var paths = Resolve(new() { [AwsConfigFiles.ConfigFileVariable] = "relative-config" });

        Assert.True(Path.IsPathFullyQualified(paths.ConfigFile));
    }
}
