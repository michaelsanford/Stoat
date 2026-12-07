using Microsoft.Extensions.Logging;
using Stoat.Core.Auth;
using Stoat.Data.Aws;

namespace Stoat.Data.Auth;

/// <summary>
/// "Sign in with AWS SSO": runs the SDK's IAM Identity Center sign-in for a profile. The SDK raises the device code
/// and verification URL through the resolver's <see cref="ISsoSignInPrompt"/> and <see cref="IBrowserLauncher"/>,
/// polls until the user approves, and stores the SSO token in its own cache (<c>~/.aws/sso/cache</c>, shared with the
/// AWS CLI). On success the resolver's cache is cleared so live connections pick up the new session.
/// </summary>
/// <remarks>
/// Cancelling stops waiting immediately and hides the prompt. The SDK's polling call takes no cancellation token,
/// so its background poll ends on its own when the device code expires; its result is then discarded.
/// </remarks>
public sealed class SdkSsoSignIn : ISsoSignIn, IDisposable
{
    private readonly IAwsCredentialResolver _resolver;
    private readonly ISsoSignInPrompt _prompt;
    private readonly ILogger<SdkSsoSignIn> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile bool _disposed;

    public SdkSsoSignIn(IAwsCredentialResolver resolver, ISsoSignInPrompt prompt, ILogger<SdkSsoSignIn> logger)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        ArgumentNullException.ThrowIfNull(prompt);
        ArgumentNullException.ThrowIfNull(logger);
        _resolver = resolver;
        _prompt = prompt;
        _logger = logger;
    }

    /// <inheritdoc />
    /// <exception cref="AuthException">The profile is not an SSO profile, or sign-in failed.</exception>
    public async Task SignInAsync(string profileName, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileName);
        ObjectDisposedException.ThrowIf(_disposed, this);

        // One sign-in at a time: a second request would open a second browser tab for the same session.
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var credentials = await _resolver.ResolveAsync(profileName, allowInteractiveSignIn: true, cancellationToken).ConfigureAwait(false);
            var sso = AwsCredentialsHelper.FindSsoCredentials(credentials);
            if (sso is null)
            {
                throw new AuthException(
                    AuthFailureKind.Unknown,
                    AuthCodes.NotSsoProfile,
                    $"AWS profile '{profileName}' does not use AWS SSO.");
            }

            var priorCallback = sso.Options.SsoVerificationCallback;
            var attemptActive = 1;
            if (priorCallback is not null)
            {
                sso.Options.SsoVerificationCallback = args =>
                {
                    if (Volatile.Read(ref attemptActive) != 0 && !cancellationToken.IsCancellationRequested)
                    {
                        priorCallback(args);
                    }
                };
            }

            Log.SsoStarted(_logger, profileName);
            try
            {
                _ = await Task.Run(credentials.GetCredentialsAsync, cancellationToken)
                    .ObserveFaults()
                    .WaitAsync(cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var mapped = AwsErrorMapper.Map(ex, profileName, isSsoProfile: true);
                Log.SsoFailed(_logger, profileName, mapped.Kind, mapped.Code);
                throw mapped;
            }
            finally
            {
                Volatile.Write(ref attemptActive, 0);
                sso.Options.SsoVerificationCallback = null;
            }

            // Every profile: others may share the same sso-session and token.
            _resolver.Invalidate();
            Log.SsoCompleted(_logger, profileName);
        }
        finally
        {
            _prompt.Hide();
            if (!_disposed)
            {
                try
                {
                    _gate.Release();
                }
                catch (ObjectDisposedException)
                {
                    // Dispose raced with the finally block; nothing left to release.
                }
            }
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _gate.Dispose();
    }
}
