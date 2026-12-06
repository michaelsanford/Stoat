using System.Globalization;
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

    /// <summary>The real code and message of a failure, for inline error text.</summary>
    public static string Failure(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception is AuthException auth
            ? $"{auth.Code}: {auth.Message}"
            : $"{exception.GetType().Name}: {exception.Message}";
    }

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
