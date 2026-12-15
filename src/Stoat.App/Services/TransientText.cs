namespace Stoat.App.Services;

/// <summary>Short-lived feedback ("Copied") that puts the old text back after a moment.</summary>
internal static class TransientText
{
    /// <summary>How long feedback such as "Copied" stays.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(2);

    /// <summary>Waits <see cref="Lifetime"/> on <paramref name="time"/>, then runs <paramref name="revert"/> (on the captured context, when there is one).</summary>
    public static async Task RevertAfterAsync(TimeProvider time, Action revert)
    {
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(revert);
        await Task.Delay(Lifetime, time);
        revert();
    }
}
