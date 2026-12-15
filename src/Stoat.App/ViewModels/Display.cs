using System.Data.Common;
using System.Globalization;
using System.Net.Sockets;
using Stoat.Core.Auth;
using Stoat.Core.Aws;

namespace Stoat.App.ViewModels;

/// <summary>Short, literal display text shared by the view models.</summary>
public static class Display
{
    /// <summary>One-line nudge shown next to profiles that use long-lived access keys.</summary>
    public const string KeysNudge = "Long-lived access keys. Prefer an SSO profile.";

    /// <summary>The auth badge: SSO, ROLE, PROC or KEYS. Web identity shows as ROLE; unknown shows nothing.</summary>
    public static string AuthBadge(AuthKind auth) => auth switch
    {
        AuthKind.Sso => "SSO",
        AuthKind.Role or AuthKind.WebIdentity => "ROLE",
        AuthKind.Process => "PROC",
        AuthKind.Keys => "KEYS",
        _ => string.Empty,
    };

    /// <summary>A list item and its place, for screen readers: "Table sales.orders, 3 of 12".</summary>
    /// <param name="name">The item's spoken name.</param>
    /// <param name="index">Its 0-based index among the items the arrows stop on.</param>
    /// <param name="count">How many items the arrows stop on.</param>
    public static string Position(string name, int index, int count)
    {
        var canada = CultureInfo.GetCultureInfo("en-CA");
        var place = $"{(index + 1).ToString("N0", canada)} of {count.ToString("N0", canada)}";
        return string.IsNullOrEmpty(name) ? place : $"{name}, {place}";
    }

    /// <summary>Countdown text: "m:ss" under an hour, "h:mm:ss" above. Negative spans show "0:00".</summary>
    public static string Countdown(TimeSpan remaining)
    {
        if (remaining < TimeSpan.Zero)
        {
            remaining = TimeSpan.Zero;
        }

        // Round up so "0:00" only shows once the token has actually expired.
        var seconds = (long)Math.Ceiling(remaining.TotalSeconds);
        var h = seconds / 3600;
        var m = seconds % 3600 / 60;
        var s = seconds % 60;
        return h > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{h}:{m:00}:{s:00}")
            : string.Create(CultureInfo.InvariantCulture, $"{m}:{s:00}");
    }

    /// <summary>
    /// Plain-language text for a failure, with the real code where one exists (SDK error code, SQLSTATE, socket error).
    /// Never a bare .NET type name.
    /// </summary>
    public static string Failure(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var (code, text) = Describe(exception);
        return code is null ? text : $"{code}: {text}";
    }

    /// <summary>The code for a failure when it has one, else a short plain label. Never a .NET type name.</summary>
    public static string FailureCode(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var (code, text) = Describe(exception);
        return code ?? text;
    }

    /// <summary>The message part of a failure without its code (the whole text when there is no code).</summary>
    public static string FailureMessage(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return Describe(exception).Text;
    }

    private static (string? Code, string Text) Describe(Exception exception)
    {
        switch (exception)
        {
            case AuthException auth:
                return (auth.Code, auth.Message);
            case TimeoutException:
                return (null, "The operation timed out. Check your network connection and try again.");
            case OperationCanceledException:
                return (null, "The operation was cancelled.");
            case UnauthorizedAccessException:
                return (null, "Access was denied. Check the file or folder permissions.");
            case SocketException socket:
                return (socket.SocketErrorCode.ToString(), "Could not reach the network endpoint. Check your connection and the endpoint address.");
            case HttpRequestException http:
                return (http.StatusCode is { } status ? ((int)status).ToString(CultureInfo.InvariantCulture) : null,
                    "The web request failed. Check your network connection and try again.");
            case DbException db:
                return (string.IsNullOrWhiteSpace(db.SqlState) ? null : db.SqlState, Message(db, "The database reported an error."));
            case FileNotFoundException or DirectoryNotFoundException:
                return (null, "The file or folder could not be found.");
            case IOException io:
                return (null, "A file could not be read or written. " + io.Message);
            default:
                return (null, Message(exception, "Something went wrong."));
        }
    }

    private static string Message(Exception exception, string fallback) =>
        string.IsNullOrWhiteSpace(exception.Message) ? fallback : exception.Message;
    /// <summary>Token lifetime choice text, e.g. "15 min", "1 hour", "12 hours", "7 days".</summary>
    public static string Lifetime(TimeSpan lifetime)
    {
        var ticks = lifetime.Ticks;
        if (ticks >= TimeSpan.TicksPerDay && ticks % TimeSpan.TicksPerDay == 0)
        {
            var d = (int)(ticks / TimeSpan.TicksPerDay);
            return d == 1 ? "1 day" : string.Create(CultureInfo.InvariantCulture, $"{d} days");
        }

        if (ticks >= TimeSpan.TicksPerHour && ticks % TimeSpan.TicksPerHour == 0)
        {
            var h = (int)(ticks / TimeSpan.TicksPerHour);
            return h == 1 ? "1 hour" : string.Create(CultureInfo.InvariantCulture, $"{h} hours");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{(int)Math.Round(lifetime.TotalMinutes)} min");
    }
}
