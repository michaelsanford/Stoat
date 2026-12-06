using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Stoat.Core.Settings;

namespace Stoat.App.Services;

/// <summary>
/// Applies the code font setting (family and size) to the SQL editor and the results grid by overriding their token
/// resources (<c>CodeEditor*</c> and <c>CodeGrid*</c> family, size and line height; line heights scale with the
/// size) at the top of the application's resources; views use them as dynamic resources, so changes
/// show at once. Clearing the setting removes the override and the design tokens apply again. Also lists the
/// installed monospaced fonts, once, off the UI thread.
/// </summary>
public sealed class CodeFontService
{
    /// <summary>Resource keys this service overrides.</summary>
    public static readonly IReadOnlyList<string> Keys =
        [EditorFamilyKey, EditorSizeKey, EditorLineHeightKey, GridFamilyKey, GridSizeKey, GridLineHeightKey];

    private const string EditorFamilyKey = "CodeEditorFontFamily";
    private const string EditorSizeKey = "CodeEditorFontSize";
    private const string EditorLineHeightKey = "CodeEditorLineHeight";
    private const string GridFamilyKey = "CodeGridFontFamily";
    private const string GridSizeKey = "CodeGridFontSize";
    private const string GridLineHeightKey = "CodeGridLineHeight";
    private const double FallbackEditorSize = 13;

    private readonly Func<IResourceDictionary?> _resources;
    private readonly Func<IReadOnlyList<string>> _listMonospaced;
    private readonly Lock _lock = new();
    private Task<IReadOnlyList<string>>? _families;
    private (string? Family, double? Size)? _applied;

    /// <summary>Creates a service that applies code font settings to the application resources.</summary>
    /// <param name="settings">The shared settings; the font follows them from now on.</param>
    /// <param name="resources">Where overrides go, normally the application's resources; null (no application) skips applying.</param>
    /// <param name="listMonospaced">Lists installed monospaced family names; called once, on the thread pool.</param>
    public CodeFontService(SettingsService settings, Func<IResourceDictionary?> resources, Func<IReadOnlyList<string>> listMonospaced)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(resources);
        ArgumentNullException.ThrowIfNull(listMonospaced);
        _resources = resources;
        _listMonospaced = listMonospaced;
        Apply(settings.Current);
        settings.Changed += (_, s) => Apply(s);
    }

    /// <summary>The bundled font's name, shown first in the font list.</summary>
    public const string BundledFamily = "JetBrains Mono";

    /// <summary>The editor's font size from the design tokens.</summary>
    public double TokenSize
    {
        get
        {
            var resources = _resources();
            if (resources is null)
            {
                return FallbackEditorSize;
            }

            return TokenValue(resources, EditorSizeKey) is double size ? size : FallbackEditorSize;
        }
    }

    /// <summary>Installed monospaced families, sorted, without the bundled font. Loaded once.</summary>
    public Task<IReadOnlyList<string>> GetMonospacedFamiliesAsync()
    {
        lock (_lock)
        {
            return _families ??= Task.Run(ListQuietly);
        }
    }

    /// <summary>Lists the installed monospaced families through Avalonia's font manager.</summary>
    public static IReadOnlyList<string> ListSystemMonospaced()
    {
        var manager = FontManager.Current;
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var family in manager.SystemFonts)
        {
            if (!manager.TryGetGlyphTypeface(new Typeface(family), out var typeface) || !IsMonospaced(typeface))
            {
                continue;
            }

            names.Add(family.Name);
        }

        return [.. names];
    }

    private static bool IsMonospaced(GlyphTypeface typeface)
    {
        if (typeface.Metrics.IsFixedPitch)
        {
            return true;
        }

        // Some monospaced fonts do not set the flag: compare a narrow and a wide glyph.
        var map = typeface.CharacterToGlyphMap;
        return map.TryGetGlyph('i', out var narrow) && map.TryGetGlyph('W', out var wide)
            && typeface.TryGetHorizontalGlyphAdvance(narrow, out var a) && typeface.TryGetHorizontalGlyphAdvance(wide, out var b)
            && a > 0 && a == b;
    }

    private IReadOnlyList<string> ListQuietly()
    {
        try
        {
            return [.. _listMonospaced().Where(n => !string.Equals(n, BundledFamily, StringComparison.OrdinalIgnoreCase))];
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            // No font manager (headless) or an unreadable font: offer the bundled font only.
            Trace.TraceWarning("Could not list installed fonts: {0}", ex.GetType().Name);
            return [];
        }
    }

    private void Apply(UserSettings settings)
    {
        if (Application.Current is not null && !Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => ApplyCore(settings));
            return;
        }

        ApplyCore(settings);
    }

    private void ApplyCore(UserSettings settings)
    {
        var wanted = (settings.EffectiveCodeFontFamily, settings.EffectiveCodeFontSize);
        if (_applied == wanted || _resources() is not { } resources)
        {
            return;
        }

        _applied = wanted;
        foreach (var key in Keys)
        {
            resources.Remove(key);
        }

        if (wanted.EffectiveCodeFontFamily is { } name)
        {
            var family = new FontFamily(name);
            resources[EditorFamilyKey] = family;
            resources[GridFamilyKey] = family;
        }

        if (wanted.EffectiveCodeFontSize is { } size)
        {
            // The grid keeps its token offset from the editor (one point smaller in the shipped tokens).
            var editorToken = TokenValue(resources, EditorSizeKey) as double? ?? FallbackEditorSize;
            var gridToken = TokenValue(resources, GridSizeKey) as double? ?? editorToken - 1;
            var gridSize = Math.Max(UserSettings.MinCodeFontSize - 1, size + (gridToken - editorToken));
            resources[EditorSizeKey] = size;
            resources[GridSizeKey] = gridSize;
            if (TokenValue(resources, EditorLineHeightKey) is double editorLine)
            {
                resources[EditorLineHeightKey] = Math.Round(editorLine * size / editorToken, 2);
            }

            if (TokenValue(resources, GridLineHeightKey) is double gridLine)
            {
                resources[GridLineHeightKey] = Math.Round(gridLine * gridSize / gridToken, 2);
            }
        }
    }

    /// <summary>The design token's value, looked up past any override at the top level.</summary>
    private static object? TokenValue(IResourceDictionary resources, string key)
    {
        foreach (var merged in resources.MergedDictionaries)
        {
            if (merged.TryGetResource(key, null, out var value))
            {
                return value;
            }
        }

        return null;
    }
}
