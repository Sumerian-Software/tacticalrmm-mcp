using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;
using TacticalRmmMcp.Modules.Authentication.Services;
using TacticalRmmMcp.Modules.Common.Models;
using TacticalRmmMcp.Modules.TacticalRmm;
using Xunit;

namespace TacticalRmmMcp.Tests;

/// <summary>
/// Regression: on the file backend, IConnectionMultiplexer used to be registered with a
/// factory that threw, so optional GetService consumers (TacticalRmmTokenRefresher) crashed
/// and every authenticated-path /mcp request returned 500.
/// </summary>
public class RedisConnectionRegistrationTests {
    private static IConfiguration Config(string? backend) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(backend is null
                ? []
                : new Dictionary<string, string?> { ["TRMM_TOKEN_STORE_BACKEND"] = backend })
            .Build();

    [Theory]
    [InlineData(null)]
    [InlineData("file")]
    public void Non_redis_backend_does_not_register_multiplexer(string? backend) {
        var services = new ServiceCollection();
        services.AddRedisConnectionIfNeeded(Config(backend));

        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IConnectionMultiplexer));
        Assert.Null(services.BuildServiceProvider().GetService<IConnectionMultiplexer>());
    }

    [Theory]
    [InlineData("redis")]
    [InlineData("Redis")]
    public void Redis_backend_registers_multiplexer(string backend) {
        var services = new ServiceCollection();
        services.AddRedisConnectionIfNeeded(Config(backend));

        Assert.Contains(services, d => d.ServiceType == typeof(IConnectionMultiplexer));
    }

    [Fact]
    public void File_backend_resolves_TacticalRmmTokenRefresher() {
        var configuration = Config("file");
        var services = new ServiceCollection();
        services.AddSingleton(new AppConfig {
            AuthBaseUrl = "http://localhost:3000",
            PublicBaseUrl = "http://localhost:3000",
            HttpPort = 3000,
            TacticalRmm = new TacticalRmmSettings {
                Url = "https://api.example.com",
                TokenStoreBackend = "file",
                TokenStorePath = Path.Combine(Path.GetTempPath(), "tacticalrmm-redis-reg-test-" + Guid.NewGuid().ToString("N"), "tokens.json")
            }
        });
        services.AddDataProtection().SetApplicationName("TacticalRmmMcp.Tests");
        services.AddLogging();
        services.AddRedisConnectionIfNeeded(configuration);
        services.AddTokenStore();
        new TacticalRmmModuleRegistrar().Register(services, configuration);

        using var sp = services.BuildServiceProvider();
        Assert.NotNull(sp.GetRequiredService<TacticalRmmMcp.Modules.TacticalRmm.SignIn.TacticalRmmSignIn>());
    }
}
