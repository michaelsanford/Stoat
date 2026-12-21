using Microsoft.Extensions.DependencyInjection;
using Stoat.App.Composition;
using Stoat.App.Services;
using Stoat.App.ViewModels;
using Stoat.Core.Auth;
using Stoat.Core.Aws;
using Stoat.Core.Clusters;
using Stoat.Core.Connections;
using Stoat.Core.Diagnostics;
using Stoat.Core.History;
using Stoat.Core.Settings;

namespace Stoat.App.Tests.Fakes;

/// <summary>Profiles and clusters modelled on the design references. Fictional account ids.</summary>
internal static class Sample
{
    public static readonly DateTimeOffset Now = new(2026, 12, 4, 15, 0, 0, TimeSpan.Zero);

    public static AwsProfile Profile(string name, AuthKind auth, string? region, string? account = null, string? role = null) =>
        new() { Name = name, Auth = auth, Region = region, AccountId = account, RoleName = role, InConfigFile = true };

    public static AwsConfigSnapshot Snapshot(params AwsProfile[] profiles) =>
        new(profiles, new Dictionary<string, SsoSession>(), [], "config", "credentials");

    public static AwsConfigSnapshot Default() => Snapshot(
        Profile("acme-prod", AuthKind.Sso, "us-east-1", "111122223333", "DSQLReadOnly"),
        Profile("acme-staging", AuthKind.Sso, "ca-central-1", "444455556666", "DSQLDeveloper"),
        Profile("ci-deployer", AuthKind.Role, "ca-central-1", "777788889999", "Deployer"),
        Profile("gha-oidc", AuthKind.WebIdentity, "us-east-2"),
        Profile("batch", AuthKind.Process, "eu-west-1"),
        Profile("sandbox", AuthKind.Keys, "us-west-2"),
        Profile("scratch", AuthKind.Sso, null));

    public static ClusterInfo Cluster(string id, string region, string? name = null, params string[] peers) =>
        new(id, $"arn:aws:dsql:{region}:111122223333:cluster/{id}", region, "ACTIVE", $"{id}.dsql.{region}.on.aws", name, peers);

    public static readonly ClusterInfo OrdersProd = Cluster("kfabtwlpgqi2nnpfzrd7xmr4ma", "us-east-1", "orders-prod", "us-east-2");

    public static readonly ClusterInfo Analytics = Cluster("u4abtwlpgqi2nnpfzrd7xmr4mb", "us-east-1", "analytics");

    public static ConnectionProfile Connection(string name, EnvironmentKind env, string profile = "acme-prod", string region = "us-east-1", string? cluster = null) =>
        ConnectionProfile.CreateDefault(env, profile, region, cluster ?? OrdersProd.Id, name);
}

/// <summary>Every fake, plus the view models built from them through the real composition root.</summary>
internal sealed class TestHarness : IDisposable
{
    private readonly ServiceProvider _provider;

    public TestHarness(IUiDispatcher? dispatcher = null, AwsConfigSnapshot? snapshot = null, Action<TestHarness>? configure = null, ThemeService? themes = null)
    {
        Aws = new FakeAwsConfigSource(snapshot ?? Sample.Default());
        Catalog.Clusters["acme-prod/us-east-1"] = [Sample.OrdersProd];
        configure?.Invoke(this);

        var services = new ServiceCollection()
            .AddSingleton<ISettingsStore>(new InMemorySettingsStore())
            .AddSingleton<TimeProvider>(Time)
            .AddSingleton<IBrowserLauncher>(Browser)
            .AddSingleton<ITextClipboard>(Clipboard)
            .AddSingleton<IFolderLauncher>(Folders)
            .AddSingleton<ICrashReportStore>(Crashes)
            .AddSingleton<ISqlFileSaver>(Saver)
            .AddSingleton<IExportSaver>(Exports);
        if (dispatcher is not null)
        {
            services.AddSingleton(dispatcher);
        }

        if (themes is not null)
        {
            services.AddSingleton(themes);
        }

        // Code fonts apply to no resources unless a headless test asks for the application's.
        services.AddSingleton(sp => new CodeFontService(sp.GetRequiredService<SettingsService>(), () => FontResources(), () => MonospacedFonts));

        services.AddSingleton<ILocalPasswordStore>(LocalPasswords);
        services
            .AddStoatUi()
            .AddStoatBackends(
                awsConfig: _ => Aws,
                clusterCatalog: _ => Catalog,
                connectionStore: _ => Store,
                connectionValidator: _ => Validator,
                connectionTester: _ => Tester,
                tokenSessions: _ => Sessions,
                ssoSignIn: sp => new FakeSsoSignIn(() => sp.GetRequiredService<ISsoSignInPrompt>()),
                schemaIntrospectors: _ => Introspectors,
                queryExecutors: _ => Executors,
                queryHistory: _ => History,
                dockerDiscovery: _ => Docker);
        _provider = services.BuildServiceProvider();
    }

    public FakeAwsConfigSource Aws { get; }

    public FakeClusterCatalog Catalog { get; } = new();

    public FakeConnectionStore Store { get; } = new();

    public FakeConnectionValidator Validator { get; } = new();

    public FakeConnectionTester Tester { get; } = new();

    public FakeDockerPostgresDiscovery Docker { get; } = new();

    public InMemoryLocalPasswordStore LocalPasswords { get; } = new();

    public FakeTokenSessionFactory Sessions { get; } = new();

    public FakeIntrospectorFactory Introspectors { get; } = new();

    public FakeQueryExecutorFactory Executors { get; } = new();

    public InMemoryQueryHistoryStore History { get; } = new();

    public FakeExportSaver Exports { get; } = new();

    public ManualTimeProvider Time { get; } = new(Sample.Now);

    public FakeBrowserLauncher Browser { get; } = new();

    public FakeClipboard Clipboard { get; } = new();

    public FakeFolderLauncher Folders { get; } = new();

    public FakeCrashReportStore Crashes { get; } = new();

    public FakeSqlFileSaver Saver { get; } = new();

    /// <summary>What the font list finds installed.</summary>
    public IReadOnlyList<string> MonospacedFonts { get; set; } = ["Cascadia Code", "Consolas", "JetBrains Mono"];

    /// <summary>Where code font overrides go; none by default.</summary>
    public Func<Avalonia.Controls.IResourceDictionary?> FontResources { get; set; } = () => null;

    public FakeSsoSignIn Sso => (FakeSsoSignIn)_provider.GetRequiredService<ISsoSignIn>();

    public T Get<T>()
        where T : notnull => _provider.GetRequiredService<T>();

    public MainWindowViewModel Main => Get<MainWindowViewModel>();

    public void Dispose() => _provider.Dispose();
}
