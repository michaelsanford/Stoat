using Microsoft.Extensions.Logging;

namespace Stoat.Core.Auth;

/// <summary>Log events for the token lifecycle. Never carries a token value.</summary>
internal static partial class TokenSessionLog
{
    [LoggerMessage(EventId = 1100, Level = LogLevel.Information, Message = "Auth token generated for connection {ConnectionId}, expires {ExpiresAt:O}")]
    public static partial void Generated(ILogger logger, Guid connectionId, DateTimeOffset expiresAt);

    [LoggerMessage(EventId = 1101, Level = LogLevel.Warning, Message = "Auth token generation failed for connection {ConnectionId}: {Kind} {Code}; state {State}")]
    public static partial void GenerationFailed(ILogger logger, Guid connectionId, AuthFailureKind kind, string code, TokenState state);

    [LoggerMessage(EventId = 1102, Level = LogLevel.Warning, Message = "Auth token expired for connection {ConnectionId}")]
    public static partial void Expired(ILogger logger, Guid connectionId);

    [LoggerMessage(EventId = 1103, Level = LogLevel.Error, Message = "A token status handler threw for connection {ConnectionId}")]
    public static partial void HandlerFailed(ILogger logger, Exception exception, Guid connectionId);
}
