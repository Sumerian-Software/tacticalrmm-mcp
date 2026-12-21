using TacticalRmmMcp.Modules.Authentication.Services;
using TacticalRmmMcp.Modules.Common.Models;
using TacticalRmmMcp.Modules.Proposals;
using TacticalRmmMcp.Modules.TacticalRmm.Caching;
using TacticalRmmMcp.Modules.TacticalRmm.Catalog;
using TacticalRmmMcp.Modules.TacticalRmm.Events;
using TacticalRmmMcp.Modules.TacticalRmm.RawApi;
using TacticalRmmMcp.Modules.TacticalRmm.Services;
using TacticalRmmMcp.Modules.TacticalRmm.SignIn;

namespace TacticalRmmMcp.Modules.TacticalRmm;

/// <summary>
/// Tactical RMM module registration — sign-in, API client, read cache, event inbox and API catalog.
/// </summary>
internal class TacticalRmmModuleRegistrar : IModuleRegistrar {
    public int Priority => 3;

    public void Register(IServiceCollection services, IConfiguration configuration) {
        services.AddSingleton(sp => sp.GetRequiredService<AppConfig>().TacticalRmm);

        services.AddHttpClient(TacticalRmmClientFactory.HttpClientName, c => {
            c.Timeout = Timeout.InfiniteTimeSpan;
            c.MaxResponseContentBufferSize = 32 * 1024 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.AddHttpClient(TacticalRmmSignIn.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(TacticalRmmSignIn.CreateHandler);
        services.AddSingleton(sp => new TacticalRmmSignIn(
            sp.GetRequiredService<TacticalRmmSettings>(),
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<ILogger<TacticalRmmSignIn>>(),
            sp.GetService<TimeProvider>()));

        var cacheOptions = TacticalRmmCacheOptions.FromConfiguration(configuration);
        services.AddSingleton(cacheOptions);
        services.AddSingleton(sp => new TacticalRmmReadCache(
            cacheOptions,
            sp.GetRequiredService<ILoggerFactory>(),
            cacheOptions.IsEnabled && cacheOptions.Mode == TacticalRmmCacheMode.Redis
                ? sp.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>()
                : null,
            sp.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(),
            sp.GetService<TimeProvider>()));
        AddEventInbox(services, configuration);
        AddProposals(services, configuration);
        services.AddScoped(sp => new TacticalRmmClientFactory(
            sp.GetRequiredService<TacticalRmmSettings>(),
            sp.GetRequiredService<McpAuthenticationService>(),
            sp.GetRequiredService<ITokenStore>(),
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<ILoggerFactory>(),
            sp.GetRequiredService<TacticalRmmReadCache>(),
            sp.GetService<TimeProvider>()));
        AddApiCatalog(services);
        AddRawApi(services, configuration);
    }

    private static void AddRawApi(IServiceCollection services, IConfiguration configuration) {
        var policyOptions = ApiPolicyOptions.FromConfiguration(configuration);
        services.AddSingleton(sp => new ApiPolicy(policyOptions, sp.GetRequiredService<ApiCatalogService>()));
        services.AddSingleton<IApiConfirmationReplayStore>(sp =>
            sp.GetService<StackExchange.Redis.IConnectionMultiplexer>() is { } redis
                ? new RedisApiConfirmationReplayStore(redis, sp.GetService<TimeProvider>() ?? TimeProvider.System)
                : new MemoryApiConfirmationReplayStore(sp.GetService<TimeProvider>() ?? TimeProvider.System));
        services.AddSingleton(sp => new ApiConfirmationTokens(
            sp.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(),
            sp.GetRequiredService<IApiConfirmationReplayStore>(),
            sp.GetService<TimeProvider>() ?? TimeProvider.System));
        services.AddSingleton<IApiWriteConfirmer>(sp => new TokenApiWriteConfirmer(sp.GetRequiredService<ApiConfirmationTokens>()));
        services.AddSingleton(sp => new ApiRawAccess(
            sp.GetRequiredService<ApiCatalogService>(),
            sp.GetRequiredService<ApiCatalogOverlay>(),
            sp.GetRequiredService<ApiPolicy>(),
            sp.GetRequiredService<IApiWriteConfirmer>(),
            sp.GetRequiredService<ILogger<ApiRawAccess>>()));
    }

    private static void AddEventInbox(IServiceCollection services, IConfiguration configuration) {
        var options = EventInboxOptions.FromConfiguration(configuration);
        services.AddSingleton(options);
        services.AddSingleton<EventInboxMetrics>();
        services.AddSingleton<IEventInbox>(sp =>
            sp.GetService<StackExchange.Redis.IConnectionMultiplexer>() is { } redis
                ? new RedisEventInbox(redis, options, sp.GetService<TimeProvider>() ?? TimeProvider.System)
                : new MemoryEventInbox(options, sp.GetService<TimeProvider>() ?? TimeProvider.System));
    }

    private static void AddProposals(IServiceCollection services, IConfiguration configuration) {
        var options = ProposalOptions.FromConfiguration(configuration);
        services.AddSingleton(options);
        services.AddSingleton<IProposalStore>(sp =>
            sp.GetService<StackExchange.Redis.IConnectionMultiplexer>() is { } redis
                ? new RedisProposalStore(redis, options, sp.GetService<TimeProvider>() ?? TimeProvider.System)
                : new MemoryProposalStore(options, sp.GetService<TimeProvider>() ?? TimeProvider.System));
    }

    private static void AddApiCatalog(IServiceCollection services) {
        services.AddSingleton(_ => ApiCatalogOptions.FromEnvironment());
        services.AddSingleton(_ => ApiCatalogOverlay.LoadEmbedded());
        services.AddSingleton<ApiCatalogService>();
        services.AddSingleton(sp => new ApiCatalogLoader(
            sp.GetRequiredService<ApiCatalogService>(),
            sp.GetRequiredService<ApiCatalogOverlay>(),
            sp.GetRequiredService<AppConfig>().TacticalRmm.Url,
            sp.GetRequiredService<ApiCatalogOptions>(),
            sp.GetRequiredService<ILogger<ApiCatalogLoader>>(),
            sp.GetService<TimeProvider>()));
        services.AddHostedService(sp => new ApiCatalogHostedService(
            sp.GetRequiredService<ApiCatalogLoader>(),
            sp.GetRequiredService<ApiCatalogService>(),
            sp.GetRequiredService<ApiCatalogOptions>()));
    }
}
