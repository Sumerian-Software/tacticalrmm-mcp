using Microsoft.AspNetCore.DataProtection;
using StackExchange.Redis;
using TacticalRmmMcp.Modules.Common.Models;

namespace TacticalRmmMcp.Modules.Authentication.Services;

internal static class OAuthFlowStoreRegistration {
    public static IServiceCollection AddOAuthFlowStore(this IServiceCollection services) {
        services.AddSingleton<IOAuthFlowStore>(CreateStore);
        return services;
    }

    private static IOAuthFlowStore CreateStore(IServiceProvider sp) {
        var appConfig = sp.GetRequiredService<AppConfig>();
        var backend = appConfig.TacticalRmm.TokenStoreBackend;

        if (string.Equals(backend, "redis", StringComparison.OrdinalIgnoreCase)) {
            if (string.IsNullOrWhiteSpace(appConfig.TacticalRmm.RedisConnection)) {
                throw new InvalidOperationException(
                    "TRMM_TOKEN_STORE_BACKEND=redis requires TRMM_REDIS_CONNECTION.");
            }
            var redis = sp.GetService<IConnectionMultiplexer>()
                ?? ConnectionMultiplexer.Connect(appConfig.TacticalRmm.RedisConnection);
            return new RedisOAuthFlowStore(
                redis,
                sp.GetRequiredService<IDataProtectionProvider>(),
                sp.GetRequiredService<ILogger<RedisOAuthFlowStore>>());
        }

        // File backend: persist + watcher for best-effort cross-pod reads.
        return new FileOAuthFlowStore(
            appConfig,
            sp.GetRequiredService<IDataProtectionProvider>(),
            sp.GetRequiredService<ILogger<FileOAuthFlowStore>>());
    }
}
