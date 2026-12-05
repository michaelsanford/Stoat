namespace Stoat.App.Input;

/// <summary>Display text for keyboard shortcuts, using the platform's command modifier.</summary>
public static class KeyCaps
{
    /// <summary>The command modifier as shown on key caps: "Cmd" on macOS, "Ctrl" elsewhere.</summary>
    public static string CommandModifier { get; } = CommandModifierFor(OperatingSystem.IsMacOS());

    internal static string CommandModifierFor(bool isMacOS) => isMacOS ? "Cmd" : "Ctrl";

    /// <summary>A shortcut that uses the command modifier, e.g. <c>Command("K")</c> is "Ctrl+K" or "Cmd+K".</summary>
    public static string Command(string keys) => Command(keys, OperatingSystem.IsMacOS());

    internal static string Command(string keys, bool isMacOS)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keys);
        return $"{CommandModifierFor(isMacOS)}+{keys}";
    }

    /// <summary>
    /// A shortcut that uses Control on every platform. Completion stays Ctrl+Space on macOS because
    /// Cmd+Space opens Spotlight.
    /// </summary>
    public static string Control(string keys)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keys);
        return $"Ctrl+{keys}";
    }
}
