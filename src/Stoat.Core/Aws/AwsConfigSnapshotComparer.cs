namespace Stoat.Core.Aws;

/// <summary>
/// Value comparison for <see cref="AwsConfigSnapshot"/>. The record's own equality compares its collections by
/// reference, so the file source uses this to raise a change only when the content differs.
/// </summary>
internal static class AwsConfigSnapshotComparer
{
    public static bool AreEquivalent(AwsConfigSnapshot? a, AwsConfigSnapshot? b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        if (a is null || b is null)
        {
            return false;
        }

        if (!string.Equals(a.ConfigFilePath, b.ConfigFilePath, StringComparison.Ordinal) ||
            !string.Equals(a.CredentialsFilePath, b.CredentialsFilePath, StringComparison.Ordinal) ||
            !a.Profiles.SequenceEqual(b.Profiles) ||
            !a.Diagnostics.SequenceEqual(b.Diagnostics) ||
            a.SsoSessions.Count != b.SsoSessions.Count)
        {
            return false;
        }

        foreach (var (name, session) in a.SsoSessions)
        {
            if (!b.SsoSessions.TryGetValue(name, out var other) || session != other)
            {
                return false;
            }
        }

        return true;
    }
}
