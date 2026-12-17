using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using TacticalRmmMcp.Modules.Authentication.Models;
using TacticalRmmMcp.Modules.Authentication.Services;
using TacticalRmmMcp.Modules.Common.Models;
using TacticalRmmMcp.Modules.TacticalRmm.Caching;
using TacticalRmmMcp.Modules.TacticalRmm.Services;
using TacticalRmmMcp.Modules.TacticalRmm.SignIn;

namespace TacticalRmmMcp.Modules.Mcp;

internal partial class TacticalRmmMcpTools {
    internal static readonly (string Capability, string Endpoint)[] PermissionProbes = [
        ("clients", "/clients/"),
        ("scripts", "/scripts/?showCommunityScripts=false"),
        ("alert_templates", "/alerts/templates/"),
        ("automation_policies", "/automation/policies/"),
        ("custom_fields", "/core/customfields/"),
        ("pending_actions", "/logs/pendingactions/"),
        ("url_actions", "/core/urlaction/"),
        ("core_settings", "/core/settings/"),
        ("keystore", "/core/keystore/"),
        ("users", "/accounts/users/"),
        ("roles", "/accounts/roles/")
    ];

    private static string ExplainStatus(int status) => status switch {
        >= 200 and < 300 => "ok",
        401 => "unauthenticated",
        403 => "forbidden (the user's Tactical RMM role doesn't allow it)",
        404 => "not found (feature not available on this server)",
        408 => "timeout",
        0 => "network error",
        _ => $"http {status}"
    };

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description(TacticalRmmMcpConstants.TrmmAuthStatusDescription)]
    public static async Task<string> TrmmAuthStatus(
        TacticalRmmClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        ITokenStore tokenStore,
        AppConfig appConfig,
        CancellationToken cancellationToken = default) {
        var client = await clientFactory.CreateClientAsync(GetContext(httpContextAccessor), cancellationToken).ConfigureAwait(false);
        if (client == null) {
            return TacticalRmmMcpConstants.AuthErrorMessage(appConfig);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(10));

        try {
            var info = await client.GetAsync<JsonElement>("/core/dashinfo/", null, cts.Token).ConfigureAwait(false);
            var session = await CurrentSessionAsync(httpContextAccessor, tokenStore, cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Serialize(new {
                authenticated = true,
                signed_in_as = session?.Principal ?? (client.UsesApiKey ? "API key (TRMM_API_KEY)" : null),
                method = client.UsesApiKey ? "api_key" : "session",
                trmm_version = Str(info, "trmm_version"),
                sso_enabled = Bool(info, "sso_enabled"),
                message = TacticalRmmMcpConstants.AuthenticatedMessage,
                login_url = TacticalRmmMcpConstants.GetLoginUrl(appConfig)
            }, ToolJsonOptions);
        } catch (UnauthorizedAccessException) {
            return TacticalRmmMcpConstants.AuthRequiredMessage(appConfig);
        } catch (TaskCanceledException) {
            return JsonSerializer.Serialize(new {
                authenticated = false,
                error = TacticalRmmMcpConstants.AuthTimeoutError,
                login_url = TacticalRmmMcpConstants.GetLoginUrl(appConfig)
            }, ToolJsonOptions);
        } catch (HttpRequestException ex) {
            return JsonSerializer.Serialize(new {
                authenticated = false,
                error = string.Format(CultureInfo.InvariantCulture, TacticalRmmMcpConstants.AuthNetworkErrorFormat, ex.Message),
                login_url = TacticalRmmMcpConstants.GetLoginUrl(appConfig)
            }, ToolJsonOptions);
        }
    }

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Show who this MCP session acts as in Tactical RMM (username and SSO provider), when the sign-in lapses if unused, " +
                 "and, with probe_permissions=true, which areas the user's Tactical RMM role can read.")]
    public static async Task<string> TrmmWhoami(
        AppConfig appConfig,
        IHttpContextAccessor? httpContextAccessor,
        ITokenStore tokenStore,
        TacticalRmmClientFactory clientFactory,
        [Description("Also probe Tactical RMM endpoints to see which areas the user's role can read")] bool probe_permissions = false,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default) {
        var client = await clientFactory.CreateClientAsync(GetContext(httpContextAccessor), cancellationToken).ConfigureAwait(false);
        if (client is null) {
            return TacticalRmmMcpConstants.AuthRequiredMessage(appConfig);
        }
        var session = await CurrentSessionAsync(httpContextAccessor, tokenStore, cancellationToken).ConfigureAwait(false);
        var identity = new {
            authenticated = true,
            signed_in_as = session?.Principal,
            method = client.UsesApiKey ? "api_key" : "session",
            trmm_url = appConfig.TacticalRmm.Url,
            lapses_if_unused_at = session is { ExpiresAt: > 0 } s
                ? DateTimeOffset.FromUnixTimeMilliseconds(s.ExpiresAt).ToString("O", CultureInfo.InvariantCulture)
                : null,
            session_started_at = session is { CreatedAt: > 0 } c
                ? DateTimeOffset.FromUnixTimeMilliseconds(c.CreatedAt).ToString("O", CultureInfo.InvariantCulture)
                : null
        };
        if (!probe_permissions) {
            return JsonSerializer.Serialize(identity, ToolJsonOptions);
        }

        var total = PermissionProbes.Length;
        var done = 0;
        McpInteractions.ReportProgress(progress, 0, total, "Probing Tactical RMM permissions...");
        var results = await Task.WhenAll(PermissionProbes.Select(async p => {
            int status;
            try {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromSeconds(8));
                status = (await client.SendRawAsync(HttpMethod.Get, p.Endpoint, null, null, cts.Token).ConfigureAwait(false)).Status;
            } catch (TaskCanceledException) {
                status = 408;
            } catch (HttpRequestException) {
                status = 0;
            }
            McpInteractions.ReportProgress(progress, Interlocked.Increment(ref done), total, $"Probed {p.Capability}");
            return new { capability = p.Capability, endpoint = p.Endpoint, status, allowed = status is >= 200 and < 300, reason = ExplainStatus(status) };
        })).ConfigureAwait(false);

        return JsonSerializer.Serialize(new {
            identity,
            permissions = new {
                allowed = results.Where(r => r.allowed).Select(r => r.capability),
                denied = results.Where(r => r.status == 403).Select(r => r.capability),
                probes = results
            }
        }, ToolJsonOptions);
    }

    [McpServerTool(ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("Sign out: revoke this session's Tactical RMM token and end the MCP session. The MCP client must sign in again afterwards.")]
    public static async Task<string> TrmmSignOut(
        AppConfig appConfig,
        IHttpContextAccessor? httpContextAccessor,
        ITokenStore tokenStore,
        TacticalRmmSignIn signIn,
        CancellationToken cancellationToken = default) {
        var session = await CurrentSessionAsync(httpContextAccessor, tokenStore, cancellationToken).ConfigureAwait(false);
        if (session is null) {
            return TacticalRmmMcpConstants.AuthRequiredMessage(appConfig);
        }
        await signIn.LogoutAsync(session.AccessToken, cancellationToken).ConfigureAwait(false);
        var removed = await tokenStore.InvalidateSessionAsync(session.SessionId).ConfigureAwait(false);
        return JsonSerializer.Serialize(new {
            success = removed,
            message = "Signed out of Tactical RMM. Reconnect the connector (or open the login URL) to sign in again.",
            login_url = TacticalRmmMcpConstants.GetLoginUrl(appConfig)
        }, ToolJsonOptions);
    }

    [McpServerTool(Name = TacticalRmmCacheObservation.ClearCacheToolName, ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Clear this session's cached Tactical RMM reads so the next calls fetch fresh data. Use when a result says it was served from cache and you need current values.")]
    public static async Task<string> TrmmClearCache(
        TacticalRmmClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        CancellationToken cancellationToken = default) {
        var client = await clientFactory.CreateClientAsync(GetContext(httpContextAccessor), cancellationToken).ConfigureAwait(false);
        if (client == null) {
            return TacticalRmmMcpConstants.AuthRequiredMessage(appConfig);
        }
        var cleared = await client.ClearSessionCacheAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(new {
            success = cleared,
            message = cleared
                ? "Cached reads for this session were cleared. Repeat the request to fetch fresh data."
                : "The cache could not be cleared. Results marked as cached expire on their own within their TTL."
        }, ToolJsonOptions);
    }

    private static async Task<UserTokenEntry?> CurrentSessionAsync(
        IHttpContextAccessor? httpContextAccessor, ITokenStore tokenStore, CancellationToken cancellationToken) {
        var ctx = httpContextAccessor?.HttpContext;
        if (ctx != null) {
            var authHeader = ctx.Request.Headers.Authorization.ToString();
            return authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                ? await tokenStore.GetTokenAsync(authHeader[7..], cancellationToken).ConfigureAwait(false)
                : null;
        }
        return await tokenStore.GetDefaultTokenAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool? Bool(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean()
            : null;
}
