using Amazon.Runtime;

namespace Stoat.Data.Diagnostics;

/// <summary>
/// Error codes for crash reports from exception types Stoat.Core cannot see. Codes only: AWS messages carry ARNs and
/// account ids, so they never reach a report. (Npgsql errors are <see cref="System.Data.Common.DbException"/>s, whose
/// SQLSTATE Core reads itself.)
/// </summary>
public static class CrashCodes
{
    /// <summary>The AWS SDK error code (for example <c>AccessDeniedException</c>), or null.</summary>
    public static string? Of(Exception exception) => exception switch
    {
        AmazonServiceException service => service.ErrorCode,
        _ => null,
    };
}
