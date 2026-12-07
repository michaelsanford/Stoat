using System.ComponentModel;
using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Threading;

namespace Stoat.App.Services;

/// <summary>
/// The operating system's "reduce motion" preference. Avalonia 12 does not expose it, so it is read here: on Windows
/// the client-area animation setting (Settings, Accessibility, Visual effects, Animation effects), on macOS
/// <c>com.apple.universalaccess reduceMotion</c>, on Linux GNOME's <c>enable-animations</c>. <c>STOAT_REDUCE_MOTION</c>
/// (1 or 0) overrides the platform. The window gets the <see cref="ClassName"/> class while motion is reduced; styles in
/// Themes/Controls.axaml and the explorer stop the spinner and the chevron rotation under it. Read once at start-up.
/// </summary>
public static class ReducedMotion
{
    /// <summary>The class on the top-level window while the platform asks for reduced motion.</summary>
    public const string ClassName = "reduce-motion";

    private const string OverrideVariable = "STOAT_REDUCE_MOTION";

    /// <summary>Reads the preference off the UI thread, then sets <see cref="ClassName"/> on <paramref name="window"/>.</summary>
    public static void Attach(TopLevel window)
    {
        ArgumentNullException.ThrowIfNull(window);
        // Only ever adds the class: the preference is read once, and a late "full motion" answer must not undo a
        // class set by anything else in the meantime.
        _ = Task.Run(Detect).ContinueWith(
            t =>
            {
                if (t.Result)
                {
                    Dispatcher.UIThread.Post(() => window.Classes.Add(ClassName));
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnRanToCompletion,
            TaskScheduler.Default);
    }

    /// <summary>True when the user or the platform asks for less motion. Never throws: unknown means full motion.</summary>
    public static bool Detect()
    {
        if (Parse(Environment.GetEnvironmentVariable(OverrideVariable)) is { } forced)
        {
            return forced;
        }

        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop");
                return key?.GetValue("UserPreferencesMask") is byte[] { Length: > 4 } mask && (mask[4] & 0x10) == 0;
            }

            if (OperatingSystem.IsMacOS())
            {
                return Run("/usr/bin/defaults", ["read", "com.apple.universalaccess", "reduceMotion"]) == "1";
            }

            if (OperatingSystem.IsLinux())
            {
                return Run("/usr/bin/gsettings", ["get", "org.gnome.desktop.interface", "enable-animations"]) == "false";
            }
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException
            or UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            // The tool or registry setting is missing on this desktop: keep full motion.
        }

        return false;
    }

    /// <summary>The override's meaning: "1"/"true" reduce, "0"/"false" do not, anything else defers to the platform.</summary>
    internal static bool? Parse(string? value) => value?.Trim().ToUpperInvariant() switch
    {
        "1" or "TRUE" or "YES" => true,
        "0" or "FALSE" or "NO" => false,
        _ => null,
    };

    private static string? Run(string file, IReadOnlyList<string> args)
    {
        var startInfo = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = Process.Start(startInfo);
        if (process is null)
        {
            return null;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            var outputTask = process.StandardOutput.ReadToEndAsync(cts.Token);
            var errorTask = process.StandardError.ReadToEndAsync(cts.Token);
            process.WaitForExitAsync(cts.Token).GetAwaiter().GetResult();
            var output = outputTask.GetAwaiter().GetResult();
            _ = errorTask.GetAwaiter().GetResult();
            return process.ExitCode == 0 ? output.Trim() : null;
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                // Process already exited or cannot be killed after timing out.
            }

            return null;
        }
    }
}
