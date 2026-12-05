namespace Stoat.Core.Logging;

/// <summary>
/// Logger category names, and the logging rules every call site follows.
/// </summary>
/// <remarks>
/// <para>Rules (from the project's non-negotiables):</para>
/// <list type="bullet">
/// <item>Never log credentials, DSQL auth tokens (<c>AuthToken.Value</c>), or AWS keys, at any level. Log
/// <c>AuthToken.ExpiresAt</c>, never the token.</item>
/// <item>No SQL text and no result data at Information or above. SQL text may appear at Debug or Trace only; result
/// rows and cell values are never logged.</item>
/// <item>Prefer identifiers that name the real thing without exposing data: connection id, cluster id, region,
/// SQLSTATE, IAM action, SDK error code, row counts and durations.</item>
/// <item>Use structured templates (<c>[LoggerMessage]</c>), not interpolated strings, so values stay separate fields.</item>
/// </list>
/// <para>The file logger passes every string through <see cref="Redactor"/>, but redaction is a safety net only.</para>
/// </remarks>
public static class LogCategories
{
    public const string Auth = "Stoat.Auth";
    public const string Aws = "Stoat.Aws";
    public const string Connections = "Stoat.Connections";
    public const string Data = "Stoat.Data";
    public const string App = "Stoat.App";
    public const string Logging = "Stoat.Logging";
}
