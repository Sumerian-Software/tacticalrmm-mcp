using TacticalRmmMcp.Modules.Authentication.Services;
using TacticalRmmMcp.Modules.Common.Models;
using TacticalRmmMcp.Modules.Mcp;

namespace TacticalRmmMcp.Modules.Authentication.Endpoints;

internal static class DesktopStatusEndpoint {
    public static void MapDesktopStatus(this IEndpointRouteBuilder app) {
        app.MapGet("/", DesktopStatus);
    }

    private static async Task<IResult> DesktopStatus(AppConfig config, ITokenStore tokenStore, CancellationToken cancellationToken) {
        var loginUrl = TacticalRmmMcpConstants.GetLoginUrl(config);
        var authenticated = await tokenStore.HasValidTokensAsync(cancellationToken).ConfigureAwait(false);
        return LoginPages.DesktopStatus(config, authenticated, loginUrl);
    }
}
