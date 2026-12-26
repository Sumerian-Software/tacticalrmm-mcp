using Microsoft.Extensions.DependencyInjection.Extensions;
using TacticalRmmMcp.Modules.Common.Models;
#pragma warning disable IDE0005
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TacticalRmmMcp.Modules.Authentication.Services;
#pragma warning restore IDE0005

namespace TacticalRmmMcp.Modules.Authentication;

/// <summary>
/// Authentication module registration — OAuth, DCR store, token storage,
/// background cleanup, and DataProtection.
/// </summary>
internal class AuthenticationModuleRegistrar : IModuleRegistrar {
    public int Priority => 2;

    public void Register(IServiceCollection services, IConfiguration configuration) {
        services.AddRedisConnectionIfNeeded(configuration);

        // DataProtection (encrypts tokens.json + clients.json at rest).
        // Keys persisted to ./data/dp-keys so they survive restarts.
        var keyDir = AppSettings.Get("TRMM_DPKEY_DIR") ?? "./data/dp-keys";
        Directory.CreateDirectory(keyDir);
        UnixFilePermissions.TrySetDirectoryUserOnly(keyDir);
        // Without a fixed name, saved data is unreadable when the server starts in another folder.
        var protection = DataProtectionKeyRing.ProtectKeys(
            services.AddDataProtection().SetApplicationName("TacticalRmmMcp").PersistKeysToFileSystem(new DirectoryInfo(keyDir)));
        if (protection == DataProtectionKeyRing.Protection.None) {
            Serilog.Log.Warning("DataProtection keys in {KeyDir} are not encrypted at rest; set {Env} to encrypt them",
                keyDir, DataProtectionKeyRing.SecretEnvName);
        } else {
            Serilog.Log.Information("DataProtection keys in {KeyDir} are encrypted at rest | protection={Protection}", keyDir, protection);
        }

        services.AddTokenStore();
        services.AddOAuthFlowStore();
        services.AddSingleton(ClientCredentialsOptions.FromConfiguration(configuration));
        services.AddSingleton<ClientRegistrationStore>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<LocalSignInThrottle>();
        services.AddSingleton<McpAuthenticationService>();
        services.AddHostedService<CleanupHostedService>();
        services.AddHostedService<DataProtectionKeyLogger>();
        services.AddHttpContextAccessor();
    }
}
