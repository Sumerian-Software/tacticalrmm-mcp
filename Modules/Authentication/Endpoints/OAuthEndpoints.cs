#pragma warning disable IDE0005 // Using directives flagged as unnecessary but are required for the code
namespace TacticalRmmMcp.Modules.Authentication.Endpoints;

/// <summary>
/// OAuth 2.1 PKCE authentication endpoints as minimal API
/// </summary>
internal static class OAuthEndpoints {
    private const string ReconnectPage =
        "<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>Tactical RMM MCP</title></head><body>" +
        "<p>To sign in again, disconnect and reconnect the Tactical RMM connector in your MCP client.</p></body></html>";

    public static void MapOAuthEndpoints(this IEndpointRouteBuilder app, bool desktop) {
        // OAuth 2.1 discovery endpoints
        app.MapProtectedResourceMetadata();
        app.MapAuthorizationServerMetadata();
        app.MapMcpSchema();

        // OAuth 2.1 PKCE flow
        app.MapDynamicClientRegistration();
        app.MapAuthorize();
        app.MapSignIn();
        app.MapTokenExchange();

        // Direct browser login (bypasses MCP client PKCE)
        if (desktop) {
            app.MapDirectLogin();
        } else {
            app.MapGet("/login", () => Results.Content(ReconnectPage, "text/html; charset=utf-8"));
        }
    }
}
