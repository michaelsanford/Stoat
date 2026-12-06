namespace Stoat.Core.Schema;

/// <summary>Short display forms of PostgreSQL type names, as <c>format_type</c> spells them.</summary>
public static class TypeNames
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
        var span = typeName.AsSpan();
        var arrayStart = span.Length;
        while (arrayStart >= 2 && span[arrayStart - 2] == '[' && span[arrayStart - 1] == ']')
        {
            arrayStart -= 2;
        }

        var core = span[..arrayStart];
        var openParen = core.IndexOf('(');
        ReadOnlySpan<char> head;
        ReadOnlySpan<char> modifier;
        ReadOnlySpan<char> tail;
        if (openParen >= 0)
        {
            var closeParen = core[(openParen + 1)..].IndexOf(')');
            if (closeParen < 0)
            {
                return typeName;
            }

            var modEnd = openParen + 1 + closeParen + 1;
            head = core[..openParen];
            modifier = core[openParen..modEnd];
            tail = core[modEnd..];
            for (var i = openParen + 1; i < modEnd - 1; i++)
            {
                if (modifier[i - openParen] is not ((>= '0' and <= '9') or ',' or ' '))
                {
                    return typeName;
                }
            }

            if (modifier.Length <= 2)
            {
                return typeName;
            }
        }
        else
        {
            head = core;
            modifier = [];
            tail = [];
        }

        if (!IsLowerWords(head) || !IsLowerWords(tail))
        {
            return typeName;
        }

        var name = tail.IsEmpty ? head.Trim().ToString() : string.Concat(head, tail).Trim();
        foreach (var (longName, shortName) in Aliases)
        {
            if (string.Equals(name, longName, StringComparison.Ordinal))
            {
                return string.Concat(shortName.AsSpan(), modifier, span[arrayStart..]);
            }
        }

        return typeName;
    }

    private static bool IsLowerWords(ReadOnlySpan<char> span)
    {
        foreach (var c in span)
        {
            if (c is not ((>= 'a' and <= 'z') or ' '))
            {
                return false;
            }
        }

        return true;
    }
}
