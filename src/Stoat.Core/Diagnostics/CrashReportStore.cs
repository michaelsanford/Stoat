using System.Globalization;
using System.Text;
using Stoat.Core.Settings;

namespace Stoat.Core.Diagnostics;

/// <summary>Crash reports on disk. Nothing here sends anything anywhere.</summary>
public interface ICrashReportStore
{
    /// <summary>The folder reports are written to. It may not exist yet.</summary>
    string Directory { get; }

    /// <summary>Writes a report synchronously. Never throws: returns null when the report could not be written.</summary>
    string? Write(CrashReport report);

    /// <summary>Fatal reports not yet offered to the user, newest first. Never throws.</summary>
    IReadOnlyList<CrashReportFile> FindUnseen();

    /// <summary>Marks every report now on disk as seen, so none is offered again. Never throws.</summary>
    void MarkSeen();
}

/// <summary>
/// Writes <c>crash-yyyyMMdd-HHmmss.txt</c> files into one folder, keeps the newest <see cref="DefaultKeep"/>, and
/// remembers which have been offered in a small <c>seen.txt</c> listing their file names.
/// </summary>
public sealed class CrashReportStore : ICrashReportStore
{
    /// <summary>How many reports are kept.</summary>
    public const int DefaultKeep = 10;

    private const string Prefix = "crash-";
    private const string Extension = ".txt";
    private const string SeenFile = "seen.txt";
    private const int MaxReadBytes = 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private readonly int _keep;
    private readonly Lock _gate = new();

    public CrashReportStore(string directory, int keep = DefaultKeep)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentOutOfRangeException.ThrowIfLessThan(keep, 1);
        Directory = directory;
        _keep = keep;
    }

    /// <summary>The store under <see cref="AppPaths.CrashDirectory"/>.</summary>
    public static CrashReportStore ForCurrentUser() => new(AppPaths.CrashDirectory);

    public string Directory { get; }

#pragma warning disable CA1031 // Runs while the process is dying or at startup: a failure must never throw.
    public string? Write(CrashReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        lock (_gate)
        {
            try
            {
                SecureFileSystem.CreateDirectory(Directory);
                var stamp = report.At.UtcDateTime.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
                for (var attempt = 1; attempt < 100; attempt++)
                {
                    var name = attempt == 1 ? $"{Prefix}{stamp}{Extension}" : $"{Prefix}{stamp}-{attempt}{Extension}";
                    var path = Path.Join(Directory, name);
                    try
                    {
                        using var stream = SecureFileSystem.OpenStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, useAsync: false);
                        var bytes = Utf8.GetBytes(report.Text);
                        stream.Write(bytes);
                        stream.Flush(flushToDisk: true);
                    }
                    catch (IOException) when (File.Exists(path))
                    {
                        continue;
                    }

                    Rotate();
                    return path;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Nowhere left to report to.
            }

            return null;
        }
    }

    public IReadOnlyList<CrashReportFile> FindUnseen()
    {
        lock (_gate)
        {
            try
            {
                var seen = ReadSeen();
                var result = new List<CrashReportFile>();
                foreach (var path in Reports())
                {
                    if (seen.Contains(Path.GetFileName(path)))
                    {
                        continue;
                    }

                    CrashReportFile? file;
                    try
                    {
                        file = Read(path);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        continue;
                    }

                    if (file is { Kind: CrashKind.Fatal })
                    {
                        result.Add(file);
                    }
                }

                return result;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return [];
            }
        }
    }

    public void MarkSeen()
    {
        lock (_gate)
        {
            try
            {
                if (!System.IO.Directory.Exists(Directory))
                {
                    return;
                }

                var names = Reports().Select(Path.GetFileName).OfType<string>();
                var temp = Path.Join(Directory, $".{SeenFile}.{Guid.NewGuid():N}.tmp");
                try
                {
                    using (var stream = SecureFileSystem.OpenStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, useAsync: false))
                    using (var writer = new StreamWriter(stream, Utf8) { NewLine = "\n" })
                    {
                        foreach (var name in names)
                        {
                            writer.WriteLine(name);
                        }

                        writer.Flush();
                        stream.Flush(flushToDisk: true);
                    }

                    File.Move(temp, Path.Join(Directory, SeenFile), overwrite: true);
                }
                finally
                {
                    SecureFileSystem.TryDeleteTempFile(temp);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Offered again next time; harmless.
            }
        }
    }
#pragma warning restore CA1031

    /// <summary>Report paths, newest first by the time in their name.</summary>
    private List<string> Reports() =>
        System.IO.Directory.Exists(Directory)
            ? System.IO.Directory.EnumerateFiles(Directory, Prefix + "*" + Extension)
                .Where(p => Path.GetFileName(p) != SeenFile)
                // The name is the report's UTC time; without the extension a same-second "-2" sorts after its first.
                .OrderByDescending(p => Path.GetFileNameWithoutExtension(p), StringComparer.Ordinal)
                .ToList()
            : [];

    private void Rotate()
    {
        foreach (var old in Reports().Skip(_keep))
        {
            try
            {
                File.Delete(old);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Old report may be open in an editor; rotation retries on the next write.
            }
        }
    }

    private HashSet<string> ReadSeen()
    {
        var path = Path.Join(Directory, SeenFile);
        return File.Exists(path)
            ? new HashSet<string>(File.ReadAllLines(path).Select(l => l.Trim()).Where(l => l.Length > 0), StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
    }

    private static CrashReportFile? Read(string path)
    {
        string text;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            var length = (int)Math.Min(stream.Length, MaxReadBytes);
            var buffer = new byte[length];
            var total = 0;
            while (total < length)
            {
                var read = stream.Read(buffer, total, length - total);
                if (read == 0)
                {
                    break;
                }

                total += read;
            }

            text = Encoding.UTF8.GetString(buffer, 0, total);
        }

        if (!text.StartsWith(CrashReportBuilder.Heading, StringComparison.Ordinal))
        {
            return null;
        }

        var kind = Field(text, "Kind") == "Fatal" ? CrashKind.Fatal : CrashKind.NonFatal;
        return new CrashReportFile(path, kind, Field(text, "Summary") ?? "Unknown error", text);
    }

    private static string? Field(string text, string name)
    {
        var prefix = name + ": ";
        var span = text.AsSpan();
        var lineIndex = 0;
        var lines = span.Split('\n');
        while (lines.MoveNext())
        {
            if (lineIndex++ >= 12)
            {
                break;
            }

            var line = span[lines.Current];
            if (line.StartsWith(prefix.AsSpan(), StringComparison.Ordinal))
            {
                return line[prefix.Length..].TrimEnd('\r').ToString();
            }
        }

        return null;
    }
}

/// <summary>A store that holds nothing: the designer, headless runs and tests that do not care.</summary>
public sealed class NullCrashReportStore : ICrashReportStore
{
    public static NullCrashReportStore Instance { get; } = new();

    public string Directory => Path.Join(Path.GetTempPath(), "stoat-no-crash-reports");

    public string? Write(CrashReport report) => null;

    public IReadOnlyList<CrashReportFile> FindUnseen() => [];

    public void MarkSeen()
    {
    }
}
