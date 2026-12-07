using System.Collections.Concurrent;
using Amazon.Runtime;
using Amazon.Runtime.CredentialManagement;
using Microsoft.Extensions.Logging;
using Stoat.Core.Auth;

namespace Stoat.Data.Aws;

/// <summary>Result of looking a profile up in the AWS files.</summary>
internal readonly record struct CredentialLookup(bool ProfileFound, AWSCredentials? Credentials);

/// <summary>
/// Resolves credentials with the SDK's <see cref="CredentialProfileStoreChain"/>, which reads <c>~/.aws/config</c> and
/// <c>~/.aws/credentials</c> (or <c>AWS_CONFIG_FILE</c> / <c>AWS_SHARED_CREDENTIALS_FILE</c>, exactly as the SDK does).
/// Credentials are cached per profile until <see cref="Invalidate"/>; the SDK's refreshing credential types renew
/// themselves inside that object. Nothing is written to disk by Stoat; the SDK keeps its own SSO token cache in
/// <c>~/.aws/sso/cache</c>, shared with the AWS CLI.
/// </summary>
public sealed class AwsCredentialResolver : IAwsCredentialResolver
{
    /// <summary>The client name registered with IAM Identity Center during SSO sign-in.</summary>
    public const string SsoClientName = "Stoat";

    private readonly Func<string, CredentialLookup> _lookup;
    private readonly ISsoSignInPrompt? _prompt;
    private readonly IBrowserLauncher? _browser;
    private readonly ILogger<AwsCredentialResolver> _logger;
    private readonly ConcurrentDictionary<string, AWSCredentials> _cache = new(StringComparer.Ordinal);

    /// <summary>Creates an AWS credential resolver using the shared config and credentials files.</summary>
    /// <param name="logger">Logger. Profile names and credential types only; never secrets.</param>
    /// <param name="prompt">Shows the SSO device code and URL. Null disables interactive sign-in.</param>
    /// <param name="browser">Opens the SSO verification page. Null disables interactive sign-in.</param>
    public AwsCredentialResolver(ILogger<AwsCredentialResolver> logger, ISsoSignInPrompt? prompt = null, IBrowserLauncher? browser = null)
        : this(LookupInSharedFiles, logger, prompt, browser)
    {
    }

    internal AwsCredentialResolver(Func<string, CredentialLookup> lookup, ILogger<AwsCredentialResolver> logger, ISsoSignInPrompt? prompt = null, IBrowserLauncher? browser = null)
    {
        ArgumentNullException.ThrowIfNull(lookup);
        ArgumentNullException.ThrowIfNull(logger);
        _lookup = lookup;
        _logger = logger;
        _prompt = prompt;
        _browser = browser;
    }

    /// <inheritdoc />
    public Task<AWSCredentials> ResolveAsync(string profileName, CancellationToken cancellationToken) =>
        ResolveAsync(profileName, allowInteractiveSignIn: false, cancellationToken);

    /// <inheritdoc />
    public async Task<AWSCredentials> ResolveAsync(string profileName, bool allowInteractiveSignIn, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileName);

        if (!allowInteractiveSignIn && _cache.TryGetValue(profileName, out var cached))
        {
            return cached;
        }

        // Profile resolution reads files and may build SDK clients: keep it off the caller's thread.
        var credentials = await Task.Run(() => Load(profileName), cancellationToken).ConfigureAwait(false);

        if (AwsCredentialsHelper.FindSsoCredentials(credentials) is { } sso)
        {
            ConfigureSso(sso, profileName, allowInteractiveSignIn);
            if (allowInteractiveSignIn)
            {
                return credentials; // Never cached: it may start a sign-in.
            }
        }

        return _cache.GetOrAdd(profileName, credentials);
    }

    /// <inheritdoc />
    public async Task<AWSCredentials> EnsureCredentialsAsync(string profileName, CancellationToken cancellationToken)
    {
        var credentials = await ResolveAsync(profileName, cancellationToken).ConfigureAwait(false);
        var isSso = AwsCredentialsHelper.FindSsoCredentials(credentials) is not null;
        try
        {
            _ = await Task.Run(credentials.GetCredentialsAsync, cancellationToken)
                .ObserveFaults()
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
            Log.CredentialsAvailable(_logger, profileName, credentials.GetType().Name);
            return credentials;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var mapped = AwsErrorMapper.Map(ex, profileName, isSsoProfile: isSso);
            Log.CredentialsFailed(_logger, profileName, mapped.Kind, mapped.Code);
            throw mapped;
        }
    }

    /// <inheritdoc />
    public void Invalidate(string? profileName = null)
    {
        if (profileName is null)
        {
            _cache.Clear();
            Log.CacheCleared(_logger, "all profiles");
        }
        else if (_cache.TryRemove(profileName, out _))
        {
            Log.CacheCleared(_logger, profileName);
        }
    }

    private AWSCredentials Load(string profileName)
    {
        CredentialLookup lookup;
        try
        {
            lookup = _lookup(profileName);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.ProfileInvalid(_logger, profileName, ex.GetType().Name);
            throw new AuthException(
                AuthFailureKind.ProfileNotFound,
                AuthCodes.InvalidProfile,
                $"AWS profile '{profileName}' is incomplete or invalid and cannot produce credentials.",
                ex);
        }

        if (!lookup.ProfileFound)
        {
            throw new AuthException(
                AuthFailureKind.ProfileNotFound,
                AuthCodes.ProfileNotFound,
                $"AWS profile '{profileName}' was not found in the AWS config or credentials file.");
        }

        if (lookup.Credentials is null)
        {
            throw new AuthException(
                AuthFailureKind.ProfileNotFound,
                AuthCodes.InvalidProfile,
                $"AWS profile '{profileName}' has no usable credential source.");
        }

        Log.ProfileResolved(_logger, profileName, lookup.Credentials.GetType().Name);
        return lookup.Credentials;
    }

    private void ConfigureSso(SSOAWSCredentials sso, string profileName, bool interactive)
    {
        sso.Options.ClientName = SsoClientName;

        if (!interactive)
        {
            // Background use: never start a login; an expired session surfaces as SsoExpired.
            sso.Options.SupportsGettingNewToken = false;
            sso.Options.SsoVerificationCallback = null;
            return;
        }

        if (_prompt is null || _browser is null)
        {
            throw new AuthException(
                AuthFailureKind.SsoExpired,
                AuthCodes.SsoSignInUnavailable,
                $"Interactive SSO sign-in is not available. Run 'aws sso login --profile {profileName}' and try again.");
        }

        var prompt = _prompt;
        var browser = _browser;
        var logger = _logger;
        sso.Options.SupportsGettingNewToken = true;
        sso.Options.SsoVerificationCallback = args => OnVerification(args, profileName, prompt, browser, logger);
    }

    internal static void OnVerification(SsoVerificationArguments args, string profileName, ISsoSignInPrompt prompt, IBrowserLauncher browser, ILogger logger)
    {
        var baseOk = IsSafeHttpsUri(args.VerificationUri, out var baseUri);
        var hasComplete = !string.IsNullOrEmpty(args.VerificationUriComplete);
        var completeOk = IsSafeHttpsUri(args.VerificationUriComplete, out var completeUri) && hasComplete;

        // Pass only validated HTTPS URLs to the prompt; invalid URLs are withheld.
        var safeUri = baseOk ? args.VerificationUri : string.Empty;
        var safeComplete = completeOk ? args.VerificationUriComplete : null;

        // The user code is a one-time public pairing code, not a credential; it is shown, never logged.
        prompt.Show(new SsoVerification(profileName, args.UserCode, safeUri, safeComplete));

        var targetOk = hasComplete ? completeOk : baseOk;
        var targetUri = completeOk ? completeUri : baseUri;
        if (targetOk)
        {
            if (!browser.TryOpen(targetUri))
            {
                Log.BrowserNotOpened(logger, profileName);
            }
        }
        else
        {
            Log.UnsafeVerificationUrl(logger, profileName);
        }
    }

    private static bool IsSafeHttpsUri(string? raw, out Uri uri)
    {
        if (Uri.TryCreate(raw, UriKind.Absolute, out var parsed)
            && parsed.Scheme == Uri.UriSchemeHttps
            && !string.IsNullOrEmpty(parsed.Host)
            && string.IsNullOrEmpty(parsed.UserInfo))
        {
            uri = parsed;
            return true;
        }

        uri = null!;
        return false;
    }

    private static CredentialLookup LookupInSharedFiles(string profileName)
    {
        // A new chain per lookup re-reads the files, so Invalidate() picks up edits.
        var chain = new CredentialProfileStoreChain();
        if (!chain.TryGetProfile(profileName, out var profile))
        {
            return new CredentialLookup(false, null);
        }

        return new CredentialLookup(true, AWSCredentialsFactory.GetAWSCredentials(profile, chain));
    }
}
