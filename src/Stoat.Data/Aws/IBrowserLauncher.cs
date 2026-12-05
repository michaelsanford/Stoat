namespace Stoat.Data.Aws;

/// <summary>
/// Opens a URL in the user's default browser. Implemented by the UI (it knows the platform); used to open the
/// AWS SSO verification page during interactive sign-in.
/// </summary>
public interface IBrowserLauncher
{
    /// <summary>Opens <paramref name="uri"/>. Returns false when no browser could be started.</summary>
    /// <remarks>Must not block; called on a thread-pool thread by the AWS SDK.</remarks>
    bool TryOpen(Uri uri);
}
