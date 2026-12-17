using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using TacticalRmmMcp.Modules.Common.Models;

namespace TacticalRmmMcp.Modules.Mcp;

internal static class TacticalRmmMcpConstants {
    internal static readonly JsonSerializerOptions ToolJsonOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal static readonly CompositeFormat AuthNetworkErrorFormat = CompositeFormat.Parse(AuthNetworkErrorTemplate);
    internal static readonly CompositeFormat AuthFailedFormat = CompositeFormat.Parse(AuthFailedTemplate);

    internal static string GetLoginUrl(AppConfig appConfig) =>
        $"{AppConfigRuntime.ResolvePublicBaseUrl(appConfig)}/login";

    internal static string AuthRequiredMessage(AppConfig appConfig) {
        var url = GetLoginUrl(appConfig);
        return JsonSerializer.Serialize(new {
            authenticated = false,
            message = "Authentication required.",
            login_url = url,
            next_step = McpRuntime.HostMode == McpHostMode.DesktopStdio
                ? "Ask the user to open login_url in a browser, sign in to Tactical RMM, then retry."
                : "Reconnect the Tactical RMM connector in the MCP client to sign in again (Tactical RMM sign-ins expire after a few idle hours)."
        }, ToolJsonOptions);
    }

    internal static string AuthErrorMessage(AppConfig appConfig) => AuthRequiredMessage(appConfig);

    private const string AuthNotice =
        "If a tool result includes login_url with authenticated=false, surface that URL to the user as the sign-in link.";

    internal const string TrmmAuthStatusDescription = $"""
        Check the current authentication status with Tactical RMM: who is signed in, how (SSO, local or API key), and this server's login URL. Call this first when the user asks anything about Tactical RMM. Times out after 10 seconds if Tactical RMM is unresponsive.

        {AuthNotice}
        """;

    internal const string AuthNetworkErrorTemplate = "Network error during authentication: {0}";
    internal const string AuthFailedTemplate = "Authentication check failed: {0}";
    internal const string AuthTimeoutError = "Authentication check timed out after 10 seconds. Tactical RMM may be slow or unreachable.";
    internal const string AuthenticatedMessage = "Authenticated. All tools available.";
}
