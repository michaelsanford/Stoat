namespace Stoat.Core.Aws;

/// <summary>Full paths of the AWS shared config and credentials files.</summary>
public sealed record AwsConfigFilePaths(string ConfigFile, string CredentialsFile);

/// <summary>Finds the AWS shared files the way the AWS CLI and SDKs do.</summary>
public static class AwsConfigFiles
{
    /// <summary>Environment variable that overrides the config file location.</summary>
    public const string ConfigFileVariable = "AWS_CONFIG_FILE";

    /// <summary>Environment variable that overrides the credentials file location.</summary>
    public const string CredentialsFileVariable = "AWS_SHARED_CREDENTIALS_FILE";

    /// <summary>
    /// The paths for the current user: <c>AWS_CONFIG_FILE</c> and <c>AWS_SHARED_CREDENTIALS_FILE</c> when set,
    /// otherwise <c>~/.aws/config</c> and <c>~/.aws/credentials</c>. A leading <c>~</c> is expanded. Files are not read.
    /// </summary>
    public static AwsConfigFilePaths Resolve() => Resolve(
        Environment.GetEnvironmentVariable,
        () => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    /// <summary>Resolves the paths with injectable environment and home-folder lookups, for tests.</summary>
    internal static AwsConfigFilePaths Resolve(Func<string, string?> getEnvironmentVariable, Func<string> getHomeDirectory)
    {
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);
        ArgumentNullException.ThrowIfNull(getHomeDirectory);
        return new AwsConfigFilePaths(
            ResolveOne(getEnvironmentVariable(ConfigFileVariable), "config", getHomeDirectory),
            ResolveOne(getEnvironmentVariable(CredentialsFileVariable), "credentials", getHomeDirectory));
    }

    /// <summary>Expands a leading <c>~</c> (alone, or followed by a directory separator) to the home folder.</summary>
    internal static string ExpandHome(string path, Func<string> getHomeDirectory)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(getHomeDirectory);
        if (path == "~")
        {
            return getHomeDirectory();
        }

        if (path.Length >= 2 && path[0] == '~' && path[1] is '/' or '\\')
        {
            var rest = path[2..].TrimStart('/', '\\');
            return rest.Length == 0 ? getHomeDirectory() : Path.Join(getHomeDirectory(), rest);
        }

        return path;
    }

    private static string ResolveOne(string? overridePath, string fileName, Func<string> getHomeDirectory)
    {
        var path = string.IsNullOrWhiteSpace(overridePath)
            ? Path.Join(getHomeDirectory(), ".aws", fileName)
            : ExpandHome(overridePath.Trim(), getHomeDirectory);
        return Path.GetFullPath(path);
    }
}
