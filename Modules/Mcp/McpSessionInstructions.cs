using TacticalRmmMcp.Modules.Authentication.Services;
using TacticalRmmMcp.Modules.Common.Models;

namespace TacticalRmmMcp.Modules.Mcp;

internal static class McpSessionInstructions {
    private static readonly System.Text.CompositeFormat HttpUnauthenticatedFormat = System.Text.CompositeFormat.Parse(HttpUnauthenticatedTemplate);
    private static readonly System.Text.CompositeFormat DesktopUnauthenticatedFormat = System.Text.CompositeFormat.Parse(DesktopUnauthenticatedTemplate);
    private static readonly System.Text.CompositeFormat AuthenticatedFormat = System.Text.CompositeFormat.Parse(AuthenticatedTemplate);

    internal static string Build(AppConfig config, bool authenticated, McpHostMode mode, bool readOnly = false) {
        var loginUrl = TacticalRmmMcpConstants.GetLoginUrl(config);
        if (authenticated) {
            return Authenticated(config, readOnly);
        }

        return mode == McpHostMode.DesktopStdio
            ? string.Format(System.Globalization.CultureInfo.InvariantCulture, DesktopUnauthenticatedFormat, loginUrl)
            : string.Format(System.Globalization.CultureInfo.InvariantCulture, HttpUnauthenticatedFormat, loginUrl);
    }

    internal static async Task<string> BuildForHttpSessionAsync(
        HttpContext context, AppConfig config, ITokenStore tokenStore, bool readOnly, CancellationToken cancellationToken) {
        if (await IsBearerSessionValidAsync(context, tokenStore, cancellationToken).ConfigureAwait(false)) {
            return Authenticated(config, readOnly);
        }

        var authenticated = await tokenStore.HasValidTokensAsync(cancellationToken).ConfigureAwait(false);
        return Build(config, authenticated, McpHostMode.Http, readOnly);
    }

    internal static async Task<bool> IsBearerSessionValidAsync(
        HttpContext context, ITokenStore tokenStore, CancellationToken cancellationToken) {
        var authHeader = context.Request.Headers.Authorization.FirstOrDefault();
        if (string.IsNullOrEmpty(authHeader) ||
            !authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) {
            return false;
        }

        var token = authHeader["Bearer ".Length..];
        return await tokenStore.IsValidSessionAsync(token, cancellationToken).ConfigureAwait(false);
    }

    private static string Authenticated(AppConfig config, bool readOnly) =>
        string.Format(System.Globalization.CultureInfo.InvariantCulture, AuthenticatedFormat, config.TacticalRmm.Url)
        + (readOnly ? ReadOnlyNote : WriteNote)
        + TimeZoneNote();

    private static string TimeZoneNote() =>
        OrgTimeZone.Configured is { } zone
            ? $"\nThe organisation's time zone is {zone.Id}. Tactical RMM stores datetimes in UTC: convert users' local times to UTC."
            : "";

    private const string AuthenticatedTemplate = """
        Tactical RMM MCP session is active for {0}.
        Call trmm_auth_status to confirm identity before sensitive operations.
        """;

    private const string WriteNote = """

        Every call runs as the signed-in Tactical RMM user, with that user's role permissions; tools the role doesn't allow are not listed. Agents are identified by their agent_id string (not hostname): find it with trmm_list_agents. Tools that run commands or scripts, reboot, or change services and updates are in the actions toolset and act on real endpoints: confirm the target agent and the exact command with the user before calling them.
        """;

    private const string ReadOnlyNote = """

        This server is read-only (TRMM_READ_ONLY=true): tools that change Tactical RMM are not listed.
        """;

    private const string DesktopUnauthenticatedTemplate = """
        AUTHENTICATION REQUIRED — no Tactical RMM session is active.

        On this first connection you must help the user sign in before any other Tactical RMM tool:
        1. Immediately tell the user they need to sign in to Tactical RMM.
        2. Give them this login URL: {0}
        3. Ask them to open it in a browser and complete sign-in (a browser window may already have opened).
        4. After they confirm sign-in, call trmm_auth_status; proceed only when authenticated=true.

        Do not call other Tactical RMM tools until authentication succeeds.
        """;

    private const string HttpUnauthenticatedTemplate = """
        AUTHENTICATION REQUIRED — authorize this MCP connection before using Tactical RMM tools.
        Your MCP client should complete OAuth using the server's protected-resource metadata.
        Browser login URL: {0}
        After connecting, call trmm_auth_status to verify authenticated=true.
        """;
}
