using Stoat.App.Services;
using Stoat.Core.Auth;
using Stoat.Core.Aws;
using Stoat.Core.Clusters;
using Stoat.Core.Connections;

namespace Stoat.App.ViewModels;

/// <summary>Creates connection form view models over the current AWS configuration and Docker discovery.</summary>
public sealed class ConnectionFormFactory
{
    private readonly IAwsConfigSource _aws;
    private readonly IClusterCatalog _catalog;
    private readonly IConnectionValidator _validator;
    private readonly IConnectionTester _tester;
    private readonly IUiDispatcher _dispatcher;
    private readonly IDockerPostgresDiscovery _docker;
    private readonly ILocalPasswordStore _passwords;

    public ConnectionFormFactory(
        IAwsConfigSource aws,
        IClusterCatalog catalog,
        IConnectionValidator validator,
        IConnectionTester tester,
        IUiDispatcher dispatcher,
        IDockerPostgresDiscovery? docker = null,
        ILocalPasswordStore? passwords = null)
    {
        ArgumentNullException.ThrowIfNull(aws);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(validator);
        ArgumentNullException.ThrowIfNull(tester);
        ArgumentNullException.ThrowIfNull(dispatcher);
        _aws = aws;
        _catalog = catalog;
        _validator = validator;
        _tester = tester;
        _dispatcher = dispatcher;
        _docker = docker ?? NullDockerPostgresDiscovery.Instance;
        _passwords = passwords ?? new InMemoryLocalPasswordStore();
    }

    /// <summary>Creates a new connection form view model over the current AWS configuration.</summary>
    /// <param name="others">Every saved connection, for name uniqueness.</param>
    /// <param name="existing">The connection to edit, or null for a new one.</param>
    /// <param name="seed">Starting values for a new connection.</param>
    public ConnectionFormViewModel Create(IReadOnlyList<ConnectionProfile> others, ConnectionProfile? existing = null, ConnectionFormSeed? seed = null) =>
        new(_aws.Current, _catalog, _validator, _tester, _dispatcher, others, existing, seed, _docker, _passwords);
}
