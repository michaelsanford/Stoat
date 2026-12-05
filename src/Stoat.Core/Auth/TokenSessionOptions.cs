namespace Stoat.Core.Auth;

/// <summary>Timing rules for <see cref="TokenSession"/>.</summary>
public sealed class TokenSessionOptions
{
    /// <summary>The defaults: refresh at T-60 s, 10 s safety margin, retries after 5 s, 15 s, then every 30 s.</summary>
    public static TokenSessionOptions Default { get; } = new();

    /// <summary>How long before expiry the silent refresh starts. Default 60 s.</summary>
    public TimeSpan RefreshLead { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The least remaining lifetime a token must have for <see cref="ITokenSession.GetTokenAsync"/> to hand it out
    /// without generating a new one. Default 10 s.
    /// </summary>
    public TimeSpan SafetyMargin { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Delays between attempts after a failed refresh while the old token is still valid. The last entry repeats.
    /// Default 5 s, 15 s, 30 s.
    /// </summary>
    public IReadOnlyList<TimeSpan> RetryDelays { get; init; } = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30)];

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(RefreshLead, TimeSpan.Zero, nameof(RefreshLead));
        ArgumentOutOfRangeException.ThrowIfLessThan(SafetyMargin, TimeSpan.Zero, nameof(SafetyMargin));
        ArgumentNullException.ThrowIfNull(RetryDelays);
        if (RetryDelays.Count == 0 || RetryDelays.Any(d => d <= TimeSpan.Zero))
        {
            throw new ArgumentException("Retry delays must contain at least one positive delay.", nameof(RetryDelays));
        }
    }
}
