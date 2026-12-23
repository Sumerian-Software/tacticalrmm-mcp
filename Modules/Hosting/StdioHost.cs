using Serilog;
using TacticalRmmMcp.Modules.Authentication.Services;
using TacticalRmmMcp.Modules.Common.Models;
using TacticalRmmMcp.Modules.Common.Security;
using TacticalRmmMcp.Modules.Mcp;

namespace TacticalRmmMcp.Modules.Hosting;

/// <summary>Desktop host: MCP over stdio, with a local OAuth listener for sign-in.</summary>
internal static class StdioHost {
    public static async Task<int> RunAsync(string[] args, AppConfig appConfig, DateTime startedAt, string logFormat) {
        Directory.CreateDirectory("logs");
        UnixFilePermissions.TrySetDirectoryUserOnly("logs");

        var builder = WebApplication.CreateBuilder(args);
        builder.Configuration.AddUserSecretsAndEnvironment(args);

        builder.UseTacticalRmmMcpSerilog(logFormat, McpHostMode.DesktopStdio);
        builder.AddTacticalRmmMcpCore(appConfig, McpHostMode.DesktopStdio)
            .WithStdioServerTransport();
        builder.Services.AddHostedService<DesktopLoginBootstrapService>();

        var actualHttpPort = HostingSetup.ProbePort(appConfig.HttpPort);
        if (actualHttpPort != appConfig.HttpPort) {
            AppConfigRuntime.EffectivePublicBaseUrl = $"http://localhost:{actualHttpPort}";
            AppConfigRuntime.PortFallbackActive = true;
            Log.Warning(
                "Port {Port} is in use; OAuth server bound to {Fallback}. Login URL updated for this session — free port {Port} and restart to use AUTH_BASE_URL again.",
                appConfig.HttpPort, AppConfigRuntime.EffectivePublicBaseUrl, appConfig.HttpPort);
        }

        builder.WebHost.ConfigureKestrel(options => {
            if (HttpStartupGuards.StdioOAuthBindAllInterfaces()) {
                options.ListenAnyIP(actualHttpPort);
            } else {
                options.ListenLocalhost(actualHttpPort);
            }
        });

        var app = builder.Build();
        app.UseMiddleware<SecurityHeadersMiddleware>();
        // A web page using DNS rebinding reaches this listener under its own host name; only loopback names and AUTH_BASE_URL are ours.
        var ownHost = new Uri(appConfig.AuthBaseUrl).Host;
        app.Use((context, next) => context.Request.Host.Host is "localhost" or "127.0.0.1" or "[::1]" or "::1"
                || string.Equals(context.Request.Host.Host, ownHost, StringComparison.OrdinalIgnoreCase)
            ? next(context)
            : Results.StatusCode(StatusCodes.Status421MisdirectedRequest).ExecuteAsync(context));
        app.MapTacticalRmmMcpCommon(startedAt, McpHostMode.DesktopStdio);

        var loginUrl = TacticalRmmMcpConstants.GetLoginUrl(appConfig);
        Log.Information("Tactical RMM MCP ready (desktop stdio)");
        if (appConfig.TacticalRmm.UsesApiKey) {
            Log.Information("Using TRMM_API_KEY until someone signs in at {LoginUrl}", loginUrl);
        } else {
            Log.Information("Sign in: {LoginUrl}", loginUrl);
        }
        Log.Information("Status page: {BaseUrl}/", AppConfigRuntime.ResolvePublicBaseUrl(appConfig));

        await app.RunAsync().ConfigureAwait(false);
        return 0;
    }
}
