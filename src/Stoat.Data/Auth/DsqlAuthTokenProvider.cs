using Amazon;
using Amazon.DSQL.Util;
using Amazon.Runtime;
using Microsoft.Extensions.Logging;
using Stoat.Core.Auth;
using Stoat.Core.Connections;
using Stoat.Data.Aws;

namespace Stoat.Data.Auth;

/// <summary>Signs a DSQL auth token. <paramref name="admin"/> selects <c>DbConnectAdmin</c> over <c>DbConnect</c>.</summary>
internal delegate Task<string> DsqlTokenGenerator(AWSCredentials credentials, RegionEndpoint region, string hostname, TimeSpan expiresIn, bool admin);

/// <summary>
/// Generates DSQL auth tokens with <see cref="DSQLAuthTokenGenerator"/>: <c>GenerateDbConnectAdminAuthTokenAsync</c> for
/// the <c>admin</c> role, <c>GenerateDbConnectAuthTokenAsync</c> for custom roles. The token is a presigned request
/// signed locally with the profile's credentials; it is returned in memory and never logged.
/// </summary>
public sealed class DsqlAuthTokenProvider : IAuthTokenProvider
{
    private readonly IAwsCredentialResolver _resolver;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<DsqlAuthTokenProvider> _logger;
    private readonly DsqlTokenGenerator _generator;

    public DsqlAuthTokenProvider(IAwsCredentialResolver resolver, TimeProvider timeProvider, ILogger<DsqlAuthTokenProvider> logger)
        : this(resolver, timeProvider, logger, GenerateWithSdk)
    {
    }

    internal DsqlAuthTokenProvider(IAwsCredentialResolver resolver, TimeProvider timeProvider, ILogger<DsqlAuthTokenProvider> logger, DsqlTokenGenerator generator)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(generator);
        _resolver = resolver;
        _timeProvider = timeProvider;
        _logger = logger;
        _generator = generator;
    }

    /// <inheritdoc />
    public async Task<AuthToken> GenerateAsync(ConnectionProfile connection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);

        var lifetime = connection.TokenLifetime;
        if (lifetime <= TimeSpan.Zero || lifetime > ConnectionProfile.MaxTokenLifetime)
        {
            throw new ArgumentOutOfRangeException(nameof(connection), lifetime, "Token lifetime must be greater than zero and at most one week.");
        }

        Connections.DsqlDataSourceFactory.ValidateHostAndRegion(connection.Host, connection.Region);

        var admin = connection.RoleKind == DbRoleKind.Admin;
        var credentials = await _resolver.ResolveAsync(connection.AwsProfile, cancellationToken).ConfigureAwait(false);
        var region = RegionEndpoint.GetBySystemName(connection.Region);
        var host = connection.Host;
        var isSso = AwsCredentialsHelper.FindSsoCredentials(credentials) is not null;

        // Captured before signing so the reported expiry is never later than the real one.
        var issuedAt = _timeProvider.GetUtcNow();
        string value;
        try
        {
            value = await Task.Run(() => _generator(credentials, region, host, lifetime, admin), cancellationToken)
                .ObserveFaults()
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var mapped = AwsErrorMapper.Map(ex, connection.AwsProfile, isSsoProfile: isSso);
            Log.TokenFailed(_logger, connection.Id, mapped.Kind, mapped.Code);
            throw mapped;
        }

        var token = new AuthToken(value, issuedAt, issuedAt + lifetime);
        Log.TokenGenerated(_logger, admin ? "DbConnectAdmin" : "DbConnect", connection.Id, token.ExpiresAt);
        return token;
    }

    private static Task<string> GenerateWithSdk(AWSCredentials credentials, RegionEndpoint region, string hostname, TimeSpan expiresIn, bool admin) =>
        admin
            ? DSQLAuthTokenGenerator.GenerateDbConnectAdminAuthTokenAsync(credentials, region, hostname, expiresIn)
            : DSQLAuthTokenGenerator.GenerateDbConnectAuthTokenAsync(credentials, region, hostname, expiresIn);
}
