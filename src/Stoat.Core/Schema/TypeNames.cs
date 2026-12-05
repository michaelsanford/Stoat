using System.Text.RegularExpressions;

namespace Stoat.Core.Schema;

/// <summary>Short display forms of PostgreSQL type names, as <c>format_type</c> spells them.</summary>
public static partial class TypeNames
{
    private static readonly (string Long, string Short)[] Aliases =
    [
        ("character varying", "varchar"),
        ("character", "char"),
        ("bit varying", "varbit"),
        ("double precision", "float8"),
        ("timestamp without time zone", "timestamp"),
        ("timestamp with time zone", "timestamptz"),
        ("time without time zone", "time"),
        ("time with time zone", "timetz"),
    ];

    /// <summary>
    /// <c>character varying(36)</c> becomes <c>varchar(36)</c>, <c>timestamp(3) with time zone</c> becomes
    /// <c>timestamptz(3)</c>; array brackets are kept and anything else is returned unchanged.
    /// </summary>
    public static string Abbreviate(string typeName)
    {
        ArgumentNullException.ThrowIfNull(typeName);
        var match = Shape().Match(typeName);
        if (!match.Success)
        {
            return typeName;
        }

        // format_type puts the modifier inside the name for time types: "timestamp(3) without time zone".
        var head = match.Groups["head"].Value;
        var modifier = match.Groups["mod"].Value;
        var tail = match.Groups["tail"].Value;
        var name = (head + tail).Trim();
        foreach (var (longName, shortName) in Aliases)
        {
            if (string.Equals(name, longName, StringComparison.Ordinal))
            {
                return shortName + modifier + match.Groups["array"].Value;
            }
        }

        return typeName;
    }

    [GeneratedRegex(@"^(?<head>[a-z ]+?)(?<mod>\([0-9, ]+\))?(?<tail>[a-z ]*)(?<array>(\[\])*)$", RegexOptions.CultureInvariant)]
    private static partial Regex Shape();
}
