using System.Text.Json;

namespace Stoat.TokenGen;

/// <summary>Reads design/tokens.json into a <see cref="TokenSet"/>.</summary>
public static class TokenLoader
{
    public static TokenSet Load(string json, IReadOnlyDictionary<string, string>? embeddedFonts = null)
    {
        embeddedFonts ??= new Dictionary<string, string>();
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });
        var root = doc.RootElement;

        var color = root.GetProperty("color");
        var themes = color.GetProperty("themes").EnumerateArray()
            .Select(t => new ThemeDef(t.GetProperty("id").GetString()!, t.GetProperty("name").GetString()!))
            .ToList();
        if (themes.Count == 0)
        {
            throw new InvalidDataException("tokens.json declares no themes.");
        }

        var seenThemes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var theme in themes)
        {
            if (!seenThemes.Add(theme.Id))
            {
                throw new InvalidDataException($"Duplicate theme id '{theme.Id}'.");
            }
        }

        var colors = color.GetProperty("tokens").EnumerateArray()
            .Select(t => new ColorToken(
                t.GetProperty("name").GetString()!,
                t.GetProperty("value").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!)))
            .ToList();

        var seenColors = new HashSet<string>(StringComparer.Ordinal);
        foreach (var token in colors)
        {
            if (!seenColors.Add(token.Name))
            {
                throw new InvalidDataException($"Duplicate colour token '{token.Name}'.");
            }
        }

        var type = root.GetProperty("type");
        var families = type.GetProperty("families").EnumerateObject()
            .ToDictionary(p => p.Name, p => Values.ToFontFamily(p.Value.GetString()!, embeddedFonts));

        var styles = new List<TypeStyle>();
        foreach (var group in type.GetProperty("groups").EnumerateArray())
        {
            var family = group.GetProperty("family").GetString()!;
            if (!families.ContainsKey(family))
            {
                throw new InvalidDataException($"Type group references unknown family '{family}'.");
            }

            foreach (var s in group.GetProperty("styles").EnumerateArray())
            {
                var size = Values.ParsePixels(s.GetProperty("fontSize").GetString()!);
                var lh = s.GetProperty("lineHeight");
                var lineHeight = lh.ValueKind == JsonValueKind.Number
                    ? Values.ResolveLineHeight(lh.GetRawText(), size, isBareNumber: true)
                    : Values.ResolveLineHeight(lh.GetString()!, size, isBareNumber: false);
                var weight = s.TryGetProperty("fontWeight", out var w) ? w.GetInt32() : 400;
                var spacing = s.TryGetProperty("letterSpacing", out var ls) ? ls.GetString() : null;
                styles.Add(new TypeStyle(
                    s.GetProperty("name").GetString()!,
                    family,
                    size,
                    lineHeight,
                    weight,
                    Values.ResolveLetterSpacing(spacing, size)));
            }
        }

        return new TokenSet(
            themes,
            colors,
            families,
            styles,
            Dimensions(root, "spacing"),
            Dimensions(root, "radius"),
            Dimensions(root, "size"));
    }

    /// <summary>
    /// Resolves every colour for one theme to #AARRGGBB, following {alias} references.
    /// Fails on missing values, unknown aliases and cycles.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ResolveColors(TokenSet set, string themeId)
    {
        ArgumentNullException.ThrowIfNull(set);
        var byName = set.Colors.ToDictionary(c => c.Name, StringComparer.Ordinal);
        var resolved = new Dictionary<string, string>(StringComparer.Ordinal);

        string Resolve(string name, Stack<string> chain)
        {
            if (resolved.TryGetValue(name, out var done))
            {
                return done;
            }

            if (chain.Contains(name))
            {
                throw new InvalidDataException($"Alias cycle in theme '{themeId}': {string.Join(" -> ", chain.Reverse())} -> {name}.");
            }

            if (!byName.TryGetValue(name, out var token))
            {
                throw new InvalidDataException($"Unknown colour token '{name}' in theme '{themeId}'.");
            }

            if (!token.Values.TryGetValue(themeId, out var raw))
            {
                throw new InvalidDataException($"Token '{name}' has no value for theme '{themeId}'.");
            }

            chain.Push(name);
            var value = Values.AliasTarget(raw) is { } target ? Resolve(target, chain) : Values.ToArgbHex(raw);
            chain.Pop();
            resolved[name] = value;
            return value;
        }

        foreach (var c in set.Colors)
        {
            Resolve(c.Name, new Stack<string>());
        }

        return resolved;
    }

    private static List<DimensionToken> Dimensions(JsonElement root, string section) =>
        root.TryGetProperty(section, out var s)
            ? s.GetProperty("tokens").EnumerateArray()
                .Select(t => new DimensionToken(t.GetProperty("name").GetString()!, Values.ParsePixels(t.GetProperty("value").GetString()!)))
                .ToList()
            : [];
}
