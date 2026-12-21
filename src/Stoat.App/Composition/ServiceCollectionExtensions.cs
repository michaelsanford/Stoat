using Avalonia;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Stoat.App.Services;
using Stoat.App.Themes;
using Stoat.App.ViewModels;
using Stoat.Core.Auth;
using Stoat.Core.Aws;
using Stoat.Core.Clusters;
using Stoat.Core.Connections;
using Stoat.Core.Diagnostics;
using Stoat.Core.Execution;
using Stoat.Core.History;
using Stoat.Core.Schema;
using Stoat.Core.Settings;

namespace Stoat.App.Composition;

/// <summary>
/// The composition root's registration points. <see cref="AddStoatUi"/> registers UI types only;
/// <see cref="AddStoatBackends"/> binds the AWS, connection and auth implementations in one call.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// View models, the theme service and UI-side services (dispatcher, clipboard, browser launcher, clock).
    /// Platform services already registered (e.g. a test clock or launcher) are kept.
    /// Requires an <see cref="ISettingsStore"/> and the backends from <see cref="AddStoatBackends"/>.
    /// </summary>
    public static IServiceCollection AddStoatUi(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IUiDispatcher, AvaloniaUiDispatcher>();
        services.TryAddSingleton<ITextClipboard, AvaloniaTextClipboard>();
        services.TryAddSingleton<IBrowserLauncher, AvaloniaBrowserLauncher>();
        services.TryAddSingleton<IFolderLauncher, AvaloniaFolderLauncher>();
        services.TryAddSingleton<ILocalPasswordStore, InMemoryLocalPasswordStore>();
        services.TryAddSingleton(PgPassResolver.Default);

        // The desktop registers the real store first; the designer and headless runs never see a report.
        services.TryAddSingleton<ICrashReportStore>(NullCrashReportStore.Instance);
        services.TryAddSingleton<AvaloniaSqlFileSaver>();
        services.TryAddSingleton<ISqlFileSaver>(sp => sp.GetRequiredService<AvaloniaSqlFileSaver>());
        services.TryAddSingleton<IExportSaver>(sp => sp.GetRequiredService<AvaloniaSqlFileSaver>());

        // Applies themes to the running application, so resolve it only after the framework has started.
        services.TryAddSingleton(sp => new SettingsService(sp.GetRequiredService<ISettingsStore>()));
        services.TryAddSingleton(sp => new ThemeService(
            sp.GetRequiredService<SettingsService>(),
            theme => StoatThemes.Apply(Application.Current ?? throw new InvalidOperationException("No application."), theme)));
        services.TryAddSingleton(sp => new CodeFontService(
            sp.GetRequiredService<SettingsService>(),
            () => Application.Current?.Resources,
            CodeFontService.ListSystemMonospaced));

        services.AddSingleton<SsoSignInPromptViewModel>();
        services.AddSingleton<ISsoSignInPrompt>(sp => sp.GetRequiredService<SsoSignInPromptViewModel>());
        services.AddSingleton<ProfileSwitcherViewModel>();
        services.AddSingleton<ConnectionsViewModel>();
        services.AddSingleton<AuthStatusViewModel>();
        services.AddSingleton<ConnectionFormFactory>();
        services.AddSingleton<SchemaCatalogs>();
        services.AddSingleton<ExplorerViewModel>();
        services.AddSingleton<CompletionViewModel>();
        services.AddSingleton<QueryTabsViewModel>();
        services.AddSingleton<CommandPaletteViewModel>();
        services.AddSingleton<ExecutionViewModel>();
        services.AddSingleton<CrashNoticeViewModel>();
        services.AddSingleton<MainWindowViewModel>();
        return services;
    }

    /// <summary>
    /// Binds the backend contracts the UI depends on. Each factory runs once (singletons). The SSO sign-in
    /// factory can resolve <see cref="ISsoSignInPrompt"/> (registered by <see cref="AddStoatUi"/>) to show
    /// the device code inline.
    /// </summary>
    public static IServiceCollection AddStoatBackends(
        this IServiceCollection services,
        Func<IServiceProvider, IAwsConfigSource> awsConfig,
        Func<IServiceProvider, IClusterCatalog> clusterCatalog,
        Func<IServiceProvider, IConnectionStore> connectionStore,
        Func<IServiceProvider, IConnectionValidator> connectionValidator,
        Func<IServiceProvider, IConnectionTester> connectionTester,
        Func<IServiceProvider, ITokenSessionFactory> tokenSessions,
        Func<IServiceProvider, ISsoSignIn> ssoSignIn,
        Func<IServiceProvider, ISchemaIntrospectorFactory> schemaIntrospectors,
        Func<IServiceProvider, IQueryExecutorFactory> queryExecutors,
        Func<IServiceProvider, IQueryHistoryStore> queryHistory,
        Func<IServiceProvider, IDockerPostgresDiscovery>? dockerDiscovery = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(awsConfig);
        ArgumentNullException.ThrowIfNull(clusterCatalog);
        ArgumentNullException.ThrowIfNull(connectionStore);
        ArgumentNullException.ThrowIfNull(connectionValidator);
        ArgumentNullException.ThrowIfNull(connectionTester);
        ArgumentNullException.ThrowIfNull(tokenSessions);
        ArgumentNullException.ThrowIfNull(ssoSignIn);
        ArgumentNullException.ThrowIfNull(schemaIntrospectors);
        ArgumentNullException.ThrowIfNull(queryExecutors);
        ArgumentNullException.ThrowIfNull(queryHistory);
        services.AddSingleton(awsConfig);
        services.AddSingleton(clusterCatalog);
        services.AddSingleton(connectionStore);
        services.AddSingleton(connectionValidator);
        services.AddSingleton(connectionTester);
        services.AddSingleton(tokenSessions);
        services.AddSingleton(ssoSignIn);
        services.AddSingleton(schemaIntrospectors);
        services.AddSingleton(queryExecutors);
        services.AddSingleton(queryHistory);
        services.AddSingleton(dockerDiscovery ?? (_ => NullDockerPostgresDiscovery.Instance));
        return services;
    }
}
