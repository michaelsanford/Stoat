using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Stoat.Data;

/// <summary>
/// Npgsql settings that must hold before Npgsql is first used. SQL rewriting is off: Npgsql then sends each command
/// text to the server as written, in one Parse message, instead of splitting it on semicolons with its own lexer. The
/// server refuses more than one statement in a prepared statement (42601), so a statement the client classified as one
/// read can never carry a second statement that the client's guards did not see. Parameters are positional (<c>$1</c>).
/// </summary>
internal static class NpgsqlSwitches
{
    public const string SqlRewriting = "Npgsql.EnableSqlRewriting";

    [ModuleInitializer]
    [SuppressMessage("Usage", "CA2255:The 'ModuleInitializer' attribute should not be used in libraries", Justification = "Must run before any Npgsql type initialises, in the app and in tests.")]
    internal static void Initialize() => AppContext.SetSwitch(SqlRewriting, false);

    /// <summary>True when SQL rewriting is off, as every command in this assembly requires.</summary>
    public static bool SqlRewritingDisabled => AppContext.TryGetSwitch(SqlRewriting, out var enabled) && !enabled;

    /// <summary>Throws if SQL rewriting is on (something set the switch back before Npgsql initialised).</summary>
    public static void EnsureSqlRewritingDisabled()
    {
        if (!SqlRewritingDisabled)
        {
            throw new InvalidOperationException("Npgsql SQL rewriting must be disabled before any connection opens.");
        }
    }
}
