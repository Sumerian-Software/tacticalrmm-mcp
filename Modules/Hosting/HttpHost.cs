using Serilog;
using TacticalRmmMcp.Modules.Authentication.Endpoints;
using TacticalRmmMcp.Modules.Authentication.Middleware;
using TacticalRmmMcp.Modules.Authentication.Services;
using TacticalRmmMcp.Modules.Common.Middleware;
using TacticalRmmMcp.Modules.Common.Models;
using TacticalRmmMcp.Modules.Common.Security;
using TacticalRmmMcp.Modules.Mcp;
using TacticalRmmMcp.Modules.TacticalRmm.Endpoints;

namespace TacticalRmmMcp.Modules.Hosting;

/// <summary>Streamable HTTP host for multi-user deployments (Docker, Kubernetes).</summary>
internal static class HttpHost {
    public static async Task<int> RunAsync(string[] args, AppConfig appConfig, DateTime startedAt, string logFormat) {
        var app = Build(args, appConfig, startedAt, logFormat);

        Log.Information("Tactical RMM MCP server running on http://localhost:{Port}", appConfig.HttpPort);
        Log.Information("MCP HTTP transport | sessionMode={SessionMode}", McpHttpTransportConfiguration.ResolveSessionMode());
        Log.Information("MCP endpoint: http://localhost:{Port}/mcp", appConfig.HttpPort);
        Log.Information("Tactical RMM sign-in methods: {Methods}", string.Join(", ", appConfig.TacticalRmm.AuthMethods));
        if (appConfig.TacticalRmm.SsoEnabled) {
            if (SignInEndpoints.SsoAvailable(appConfig)) {
                Log.Information("SSO callback base: {SsoBase} (cookie domain {Domain})",
                    appConfig.TacticalRmm.SsoBaseUrl, appConfig.TacticalRmm.SsoCookieDomain);
            } else {
                Log.Warning(
                    "SSO is on but {SsoBase} isn't under the Tactical RMM cookie domain {Domain}, so SSO sign-in is hidden. " +
                    "Serve the /sso routes from a host under {Domain} (TRMM_SSO_BASE_URL) or set TRMM_SSO_COOKIE_DOMAIN.",
                    appConfig.TacticalRmm.SsoBaseUrl, appConfig.TacticalRmm.SsoCookieDomain, appConfig.TacticalRmm.SsoCookieDomain);
            }
        }
        if (appConfig.TacticalRmm.UsesApiKey) {
            Log.Warning("TRMM_API_KEY is ignored in HTTP mode: every MCP user signs in as themselves. " +
                "Use MCP_CLIENT_CREDENTIALS_ENABLED with TRMM_SERVICE_API_KEY for headless callers.");
        }

        await app.RunAsync().ConfigureAwait(false);
        return 0;
    }

    internal static WebApplication Build(
        string[] args, AppConfig appConfig, DateTime startedAt, string logFormat,
        Action<WebApplicationBuilder>? configure = null) {
        HttpStartupGuards.EnsureHttpModeSecurity();
        DataProtectionKeyRing.EnsureProtectedForServer();
        HttpStartupGuards.EnsureUrlsUseTls(
            ("TRMM_URL", appConfig.TacticalRmm.Url),
            ("AUTH_BASE_URL", appConfig.AuthBaseUrl),
            ("PUBLIC_BASE_URL", appConfig.PublicBaseUrl),
            ("TRMM_SSO_BASE_URL", appConfig.TacticalRmm.SsoEnabled ? appConfig.TacticalRmm.SsoBaseUrl : null));

        var builder = WebApplication.CreateBuilder(args);
        builder.Configuration.AddUserSecretsAndEnvironment(args);

        // HTTP/AKS mode: never silently fall back to "default" session for handlers
        // that lack an HttpContext. Each request must carry its own bearer.
        TokenStoreRuntime.DisableDefaultFallback = true;

        builder.UseTacticalRmmMcpSerilog(logFormat, McpHostMode.Http);
        builder.AddTacticalRmmMcpCore(appConfig, McpHostMode.Http)
            .WithHttpTransport(McpHttpTransportConfiguration.Configure);

        // Trust X-Forwarded-* only from TRUSTED_PROXY_CIDRS (private ranges by default).
        TrustedProxyConfiguration.Configure(builder.Services);
        builder.Services.AddHsts(o => {
            o.Preload = true;
            o.IncludeSubDomains = true;
            o.MaxAge = TimeSpan.FromDays(180);
        });
        builder.Services.AddMcpCors();
        builder.WebHost.ConfigureKestrel(options => {
            options.ListenAnyIP(appConfig.HttpPort);
        });
        configure?.Invoke(builder);

        var app = builder.Build();

        app.UseForwardedHeaders();
        app.UseHsts();
        app.UseMiddleware<SecurityHeadersMiddleware>();
        app.UseCors(McpCorsConfiguration.PolicyName);
        app.MapTacticalRmmMcpCommon(startedAt, McpHostMode.Http);
        app.MapTacticalRmmWebhook();

        app.UseWhen(
            ctx => ctx.Request.Path.StartsWithSegments("/mcp"),
            branch => {
                branch.UseMiddleware<RequestLoggingMiddleware>();
                branch.UseMiddleware<McpAuthenticationMiddleware>();
            });

        app.MapMcp("/mcp").DisableAntiforgery();
        return app;
    }
}
