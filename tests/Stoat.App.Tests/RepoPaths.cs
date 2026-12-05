namespace Stoat.App.Tests;

internal static class RepoPaths
{
    /// <summary>The repository root: the nearest ancestor of the test binaries that holds Stoat.slnx.</summary>
    public static string Root { get; } = FindRoot();

    private static string FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Stoat.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException($"Stoat.slnx not found above {AppContext.BaseDirectory}.");
    }
}
