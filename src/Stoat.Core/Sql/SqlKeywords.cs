using System.Collections.Frozen;

namespace Stoat.Core.Sql;

/// <summary>A built-in function offered by completion.</summary>
/// <param name="Name">Lower-case name.</param>
/// <param name="Signature">Short signature for the detail column, e.g. <c>count(expr) → bigint</c>.</param>
public sealed record SqlFunction(string Name, string Signature);

/// <summary>
/// The PostgreSQL words Stoat colours and completes. Keywords are the reserved words and clause words; words that are
/// often column names (<c>name</c>, <c>value</c>, <c>level</c>) are left out so they colour as identifiers.
/// </summary>
public static class SqlKeywords
{
    private static readonly string[] KeywordList =
    [
        "abort", "add", "all", "alter", "analyse", "analyze", "and", "any", "array", "as", "asc", "async", "asymmetric",
        "begin", "between", "both", "buffers", "by", "cascade", "case", "cast", "check", "collate", "column", "commit",
        "committed", "concurrently", "conflict", "constraint", "costs", "create", "cross", "current_date",
        "current_time", "current_timestamp", "current_user", "deallocate", "declare", "default", "deferrable", "delete",
        "desc", "distinct", "do", "drop", "else", "end", "escape", "except", "exclude", "execute", "exists", "explain",
        "false", "fetch", "filter", "first", "following", "for", "foreign", "from", "full", "function", "grant", "group",
        "groups", "having", "if", "ilike", "immutable", "in", "include", "index", "inner", "insert", "intersect", "into",
        "is", "isnull", "isolation", "join", "key", "language", "last", "lateral", "leading", "left", "like", "limit",
        "local", "materialized", "natural", "not", "nothing", "notnull", "null", "nulls", "offset", "on", "only", "or",
        "order", "outer", "over", "owner", "partition", "preceding", "prepare", "primary", "range", "read", "recursive",
        "references", "rename", "repeatable", "replace", "returning", "returns", "revoke", "right", "role", "rollback",
        "row", "rows", "schema", "select", "sequence", "serializable", "session_user", "set", "show", "similar", "some",
        "stable", "start", "symmetric", "table", "temp", "temporary", "then", "to", "trailing", "transaction", "true",
        "truncate", "unbounded", "union", "unique", "unlogged", "update", "user", "using", "vacuum", "values",
        "variadic", "verbose", "view", "volatile", "when", "where", "window", "with", "within", "work", "write",
    ];

    private static readonly string[] TypeList =
    [
        "bigint", "bigserial", "bit", "bool", "boolean", "bytea", "char", "character", "cidr", "date", "decimal",
        "double", "float", "float4", "float8", "inet", "int", "int2", "int4", "int8", "integer", "interval", "json",
        "jsonb", "macaddr", "money", "numeric", "precision", "real", "serial", "smallint", "smallserial", "text", "time",
        "timestamp", "timestamptz", "timetz", "tsquery", "tsvector", "uuid", "varbit", "varchar", "varying", "xml",
        "zone",
    ];

    private static readonly FrozenSet<string> KeywordSet = KeywordList.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> KeywordLookup =
        KeywordSet.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly FrozenSet<string> TypeSet = TypeList.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> TypeLookup =
        TypeSet.GetAlternateLookup<ReadOnlySpan<char>>();

    /// <summary>Keywords for completion, lower case, alphabetical.</summary>
    public static IReadOnlyList<string> Keywords { get; } = [.. KeywordList.Order(StringComparer.Ordinal)];

    /// <summary>Built-in types, lower case.</summary>
    public static IReadOnlyList<string> Types { get; } = [.. TypeList.Order(StringComparer.Ordinal)];

    /// <summary>Common built-in functions, for completion.</summary>
    public static IReadOnlyList<SqlFunction> Functions { get; } =
    [
        new("abs", "abs(x)"),
        new("age", "age(timestamp, timestamp) → interval"),
        new("array_agg", "array_agg(expr) → array"),
        new("avg", "avg(expr) → numeric"),
        new("ceil", "ceil(x)"),
        new("coalesce", "coalesce(value, ...)"),
        new("concat", "concat(value, ...) → text"),
        new("concat_ws", "concat_ws(sep, value, ...) → text"),
        new("count", "count(expr) → bigint"),
        new("current_setting", "current_setting(name) → text"),
        new("date_part", "date_part(field, source) → double precision"),
        new("date_trunc", "date_trunc(field, source) → timestamp"),
        new("dense_rank", "dense_rank() → bigint"),
        new("extract", "extract(field from source) → numeric"),
        new("first_value", "first_value(expr)"),
        new("floor", "floor(x)"),
        new("format", "format(formatstr, ...) → text"),
        new("gen_random_uuid", "gen_random_uuid() → uuid"),
        new("generate_series", "generate_series(start, stop[, step])"),
        new("greatest", "greatest(value, ...)"),
        new("json_agg", "json_agg(expr) → json"),
        new("json_build_object", "json_build_object(key, value, ...) → json"),
        new("jsonb_agg", "jsonb_agg(expr) → jsonb"),
        new("jsonb_build_object", "jsonb_build_object(key, value, ...) → jsonb"),
        new("jsonb_set", "jsonb_set(target, path, new_value) → jsonb"),
        new("lag", "lag(expr[, offset[, default]])"),
        new("last_value", "last_value(expr)"),
        new("lead", "lead(expr[, offset[, default]])"),
        new("least", "least(value, ...)"),
        new("left", "left(text, n) → text"),
        new("length", "length(text) → integer"),
        new("lower", "lower(text) → text"),
        new("lpad", "lpad(text, length[, fill]) → text"),
        new("ltrim", "ltrim(text[, chars]) → text"),
        new("max", "max(expr)"),
        new("md5", "md5(text) → text"),
        new("min", "min(expr)"),
        new("mod", "mod(y, x)"),
        new("now", "now() → timestamptz"),
        new("ntile", "ntile(buckets) → integer"),
        new("nullif", "nullif(value1, value2)"),
        new("position", "position(substring in text) → integer"),
        new("power", "power(a, b)"),
        new("random", "random() → double precision"),
        new("rank", "rank() → bigint"),
        new("regexp_replace", "regexp_replace(text, pattern, replacement[, flags]) → text"),
        new("replace", "replace(text, from, to) → text"),
        new("right", "right(text, n) → text"),
        new("round", "round(x[, digits])"),
        new("row_number", "row_number() → bigint"),
        new("rpad", "rpad(text, length[, fill]) → text"),
        new("rtrim", "rtrim(text[, chars]) → text"),
        new("split_part", "split_part(text, delimiter, n) → text"),
        new("sqrt", "sqrt(x)"),
        new("string_agg", "string_agg(expr, delimiter) → text"),
        new("strpos", "strpos(text, substring) → integer"),
        new("substring", "substring(text from start for count) → text"),
        new("sum", "sum(expr)"),
        new("to_char", "to_char(value, format) → text"),
        new("to_date", "to_date(text, format) → date"),
        new("to_number", "to_number(text, format) → numeric"),
        new("to_timestamp", "to_timestamp(text, format) → timestamptz"),
        new("trim", "trim([both] [chars from] text) → text"),
        new("trunc", "trunc(x[, digits])"),
        new("unnest", "unnest(array) → setof element"),
        new("upper", "upper(text) → text"),
    ];

    public static bool IsKeyword(ReadOnlySpan<char> word) => KeywordLookup.Contains(word);

    public static bool IsType(ReadOnlySpan<char> word) => TypeLookup.Contains(word);
}
