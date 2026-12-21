using System.Globalization;
using StackExchange.Redis;
using TacticalRmmMcp.Modules.Authentication.Services;
using TacticalRmmMcp.Modules.Mcp;
using TacticalRmmMcp.Modules.TacticalRmm.Endpoints;
using TacticalRmmMcp.Modules.Triggers;

namespace TacticalRmmMcp.Modules.AlertWorker;

internal sealed class AlertWorkerModuleRegistrar : IModuleRegistrar {
    internal const string ModelHttpClientName = "alert-worker-model";
    internal const string McpHttpClientName = "alert-worker-mcp";

    public int Priority => 5;

    public void Register(IServiceCollection services, IConfiguration configuration) {
        var httpPort = int.TryParse(configuration["HTTP_PORT"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) ? port : 3000;
        var toolsets = McpToolsets.FromConfiguration(configuration, webhookReceiver: TacticalRmmWebhookEndpoint.IsEnabled);
        var options = AlertWorkerOptions.FromConfiguration(configuration, McpRuntime.HostMode, httpPort, toolsets);
        if (options.Enabled && !TacticalRmmWebhookEndpoint.IsEnabled) {
            throw new InvalidOperationException(
                $"The alert worker runs on alert webhook deliveries: set {TacticalRmmWebhookEndpoint.WebhookSecretEnv} and the Tactical RMM URL action.");
        }
        services.AddSingleton(options);
        services.AddHttpClient(ModelHttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan);
        services.AddHttpClient(McpHttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan);
        services.AddSingleton<IAlertModelClient>(sp => {
            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(ModelHttpClientName);
            return options.Provider == AlertModelProvider.Anthropic
                ? new AnthropicModelClient(http, options)
                : new OpenAiCompatibleModelClient(http, options);
        });
        services.AddSingleton(sp => new AlertWorkerAgent(sp.GetRequiredService<IAlertModelClient>(), options));
        services.AddSingleton<IAlertRunBudget>(sp =>
            sp.GetService<IConnectionMultiplexer>() is { } redis ? new RedisAlertRunBudget(redis) : new MemoryAlertRunBudget());
        services.AddSingleton(sp => new AlertWorkerService(
            options,
            sp.GetRequiredService<AlertWorkerAgent>(),
            sp.GetRequiredService<ITokenStore>(),
            sp.GetRequiredService<ITriggerDedupeStore>(),
            sp.GetRequiredService<IAlertRunBudget>(),
            async (bearer, ct) => await McpLoopbackToolHost.ConnectAsync(options.McpUrl!, bearer,
                sp.GetRequiredService<IHttpClientFactory>().CreateClient(McpHttpClientName), sp.GetRequiredService<ILoggerFactory>(), ct).ConfigureAwait(false),
            sp.GetService<TimeProvider>() ?? TimeProvider.System,
            sp.GetRequiredService<ILogger<AlertWorkerService>>()));
        if (options.Enabled) {
            services.AddHostedService(sp => sp.GetRequiredService<AlertWorkerService>());
        }
    }
}
