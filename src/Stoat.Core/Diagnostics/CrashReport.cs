using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Stoat.Core.Auth;

namespace Stoat.Core.Diagnostics;

/// <summary>Whether the process was ending when the report was written.</summary>
public enum CrashKind
{
    /// <summary>The process ended: offered to the user on the next start.</summary>
    Fatal,

    /// <summary>Recorded while the app kept running (an unobserved task exception): kept on disk, never offered.</summary>
    NonFatal,
}

/// <summary>A rendered crash report. <see cref="Text"/> is what goes to disk, the clipboard and the issue body.</summary>
public sealed record CrashReport(CrashKind Kind, DateTimeOffset At, string Summary, string Text);

/// <summary>A crash report found on disk.</summary>
public sealed record CrashReportFile(string Path, CrashKind Kind, string Summary, string Text)
{
    public string FileName => System.IO.Path.GetFileName(Path);
}

/// <summary>What the report says about the machine. Nothing here identifies the user or their AWS accounts.</summary>
public sealed record CrashEnvironment(string AppVersion, string OperatingSystem, string Architecture, string Runtime, string? HomeDirectory)
{
    /// <summary>The running process: entry assembly informational version, OS, architecture and .NET version.</summary>
    public static CrashEnvironment Current()
    {
        var assembly = Assembly.GetEntryAssembly();
        var version = assembly?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly?.GetName().Version?.ToString()
            ?? "unknown";
        string? home = null;
        try
        {
            home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }
        catch (PlatformNotSupportedException)
        {
            // Home directory is optional; path redaction skips home-path stripping when unavailable.
        }

        return new CrashEnvironment(
            version,
            RuntimeInformation.OSDescription,
            $"{RuntimeInformation.OSArchitecture} (process {RuntimeInformation.ProcessArchitecture})",
            RuntimeInformation.FrameworkDescription,
            home);
    }
}

/// <summary>
/// Renders an exception chain as a crash report: type names, HResults, stack frames (method, file name and line) and
/// inner or aggregated exceptions. Never SQL, result data, credentials, connection details or profile names: messages
/// pass through <see cref="CrashScrubber.SafeMessage"/>, which drops all but framework text, and database or AWS
/// errors contribute only their error code.
/// </summary>
public static partial class CrashReportBuilder
{
    private const int MaxExceptions = 32;
    private const int MaxDepth = 8;
    private const int MaxFrames = 64;

    /// <summary>The line every report starts with.</summary>
    public const string Heading = "Stoat crash report";

    /// <summary>Builds a report. <paramref name="codeOf"/> supplies an error code for exception types Core cannot see.</summary>
    public static CrashReport Build(
        Exception exception,
        CrashKind kind,
        string source,
        DateTimeOffset at,
        CrashEnvironment environment,
        Func<Exception, string?>? codeOf = null)
    {
        ArgumentNullException.ThrowIfNull(exception);
        ArgumentNullException.ThrowIfNull(environment);
        var summary = Summarise(exception);
        var home = environment.HomeDirectory;
        var text = new StringBuilder()
            .AppendLine(Heading)
            .Append("Kind: ").AppendLine(kind == CrashKind.Fatal ? "Fatal" : "Non-fatal")
            .Append("Source: ").AppendLine(CrashScrubber.Scrub(source, home))
            .Append("Time: ").AppendLine(at.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture))
            .Append("Summary: ").AppendLine(summary)
            .Append("Version: ").AppendLine(CrashScrubber.Scrub(environment.AppVersion, home))
            .Append("OS: ").AppendLine(CrashScrubber.Scrub(environment.OperatingSystem, home))
            .Append("Architecture: ").AppendLine(environment.Architecture)
            .Append("Runtime: ").AppendLine(environment.Runtime)
            .AppendLine()
            .AppendLine("This report holds no SQL, query results, credentials, profile names or connection details.")
            .AppendLine("Exception messages are left out, except framework text, which is masked.")
            .AppendLine();

        var count = 0;
        var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        Append(text, exception, "Exception", 0, home, codeOf, seen, ref count);
        return new CrashReport(kind, at, summary, text.ToString());
    }

    /// <summary>Outermost exception type and the first frame that has a method name.</summary>
    internal static string Summarise(Exception exception)
    {
        var type = exception.GetType().FullName ?? exception.GetType().Name;
        var frame = Frames(exception).FirstOrDefault();
        return frame is null ? type : $"{type} in {frame.Method}";
    }

    private static void Append(
        StringBuilder text,
        Exception exception,
        string label,
        int depth,
        string? home,
        Func<Exception, string?>? codeOf,
        HashSet<Exception> seen,
        ref int count)
    {
        var indent = new string(' ', depth * 2);
        if (!seen.Add(exception))
        {
            text.Append(indent).Append(label).AppendLine(": (repeated)");
            return;
        }

        if (++count > MaxExceptions)
        {
            text.Append(indent).Append(label).AppendLine(": (more exceptions left out)");
            return;
        }

        var type = exception.GetType();
        text.Append(indent).Append(label).Append(": ").Append(type.FullName ?? type.Name)
            .Append(" (HResult 0x").Append(exception.HResult.ToString("X8", CultureInfo.InvariantCulture)).AppendLine(")");

        if (CodeOf(exception, codeOf) is { } code)
        {
            text.Append(indent).Append("  Code: ").AppendLine(code);
        }

        text.Append(indent).Append("  Message: ").AppendLine(CrashScrubber.SafeMessage(exception, home) ?? "(left out)");

        var frames = Frames(exception).ToList();
        foreach (var frame in frames.Take(MaxFrames))
        {
            text.Append(indent).Append("  at ").Append(frame.Method);
            if (frame.File is { } file)
            {
                text.Append(" in ").Append(file).Append(":line ").Append(frame.Line.ToString(CultureInfo.InvariantCulture));
            }

            text.AppendLine();
        }

        if (frames.Count > MaxFrames)
        {
            text.Append(indent).Append("  (").Append((frames.Count - MaxFrames).ToString(CultureInfo.InvariantCulture)).AppendLine(" more frames)");
        }

        if (depth + 1 >= MaxDepth)
        {
            if (exception.InnerException is not null)
            {
                text.Append(indent).AppendLine("  (deeper inner exceptions left out)");
            }

            return;
        }

        if (exception is AggregateException aggregate)
        {
            var inner = aggregate.InnerExceptions;
            for (var i = 0; i < inner.Count; i++)
            {
                Append(text, inner[i], $"Inner exception {i + 1} of {inner.Count}", depth + 1, home, codeOf, seen, ref count);
            }
        }
        else if (exception.InnerException is { } innerException)
        {
            Append(text, innerException, "Inner exception", depth + 1, home, codeOf, seen, ref count);
        }
    }

    private static string? CodeOf(Exception exception, Func<Exception, string?>? codeOf)
    {
        var code = exception switch
        {
            DbException db => db.SqlState,
            AuthException auth => auth.Code,
            _ => null,
        };
        if (code is null && codeOf is not null)
        {
            try
            {
                code = codeOf(exception);
            }
#pragma warning disable CA1031 // A failing hook must not cost the report.
            catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
            {
                code = null;
            }
        }

        return CrashScrubber.SafeCode(code);
    }

    private sealed record Frame(string Method, string? File, int Line);

    private static StackFrame[] RawFrames(Exception exception)
    {
        try
        {
            return new StackTrace(exception, fNeedFileInfo: true).GetFrames();
        }
#pragma warning disable CA1031 // Symbol reading can fail in odd ways while the process is dying; frames are optional.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            return [];
        }
    }

    private static IEnumerable<Frame> Frames(Exception exception)
    {
        foreach (var frame in RawFrames(exception))
        {
            var method = DiagnosticMethodInfo.Create(frame);
            if (method is null)
            {
                continue;
            }

            var name = MethodName(method.DeclaringTypeName, method.Name);
            var file = frame.GetFileName();

            // File name only: full paths are build-machine paths and can carry a user name.
            yield return new Frame(name, string.IsNullOrEmpty(file) ? null : Path.GetFileName(file.Replace('\\', '/')), frame.GetFileLineNumber());
        }
    }

    /// <summary>Folds compiler-generated async state machines back to the method they came from.</summary>
    internal static string MethodName(string? declaringType, string method)
    {
        if (declaringType is null)
        {
            return method;
        }

        if (method == "MoveNext" && StateMachinePattern().Match(declaringType) is { Success: true } m)
        {
            return $"{m.Groups["type"].Value}.{m.Groups["method"].Value}";
        }

        return $"{declaringType}.{method}";
    }

    [GeneratedRegex(@"^(?<type>.+)\+<(?<method>[^>]+)>d__\d+$", RegexOptions.CultureInvariant)]
    private static partial Regex StateMachinePattern();
}
