using System.Net;
using TacticalRmmMcp.Modules.Common.Models;

namespace TacticalRmmMcp.Modules.Authentication.Endpoints;

internal static class LoginPages {
    internal static IResult Success(AppConfig config) => PageLayout.Html(config, "Signed in to Tactical RMM", """
        <h1>Signed in to Tactical RMM</h1>
        <p class="ok">Authentication succeeded.</p>
        <p>You can close this tab and return to your MCP client. Retry your Tactical RMM request; no restart is needed.</p>
        """);

    internal static IResult Reconnect(AppConfig config) => PageLayout.Html(config, "Reconnect to sign in", """
        <h1>Reconnect to sign in</h1>
        <p>To sign in again, disconnect and reconnect the Tactical RMM connector in your MCP client.</p>
        """);

    internal static IResult DesktopStatus(AppConfig config, bool authenticated, string loginUrl) {
        var login = WebUtility.HtmlEncode(loginUrl);
        var status = authenticated
            ? """<p class="ok">Signed in. Return to your MCP client and retry your request.</p>"""
            : $"""<p class="warn">Not signed in yet.</p><p><a class="btn" href="{login}">Sign in to Tactical RMM</a></p>""";
        return PageLayout.Html(config, "Tactical RMM MCP", $"""
            <h1>Desktop sign-in</h1>
            <p class="muted">Tactical RMM: <code>{WebUtility.HtmlEncode(config.TacticalRmm.Url)}</code></p>
            {status}
            <p class="muted">Sign-in URL: <code>{login}</code></p>
            """);
    }
}
