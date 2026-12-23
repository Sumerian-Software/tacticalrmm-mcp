using System.Net;
using System.Text;
using TacticalRmmMcp.Modules.Common.Models;
using TacticalRmmMcp.Modules.TacticalRmm.SignIn;

namespace TacticalRmmMcp.Modules.Authentication.Endpoints;

internal static class SignInPages {
    internal static IResult Chooser(
        AppConfig config, string state, IReadOnlyList<SsoProvider> providers, string? ssoProblem, string? error, string? requester = null) {
        var settings = config.TacticalRmm;
        var body = new StringBuilder();
        body.Append("<h1>Sign in to Tactical RMM</h1>");
        body.Append("<p class=\"muted\"><code>").Append(E(settings.Url)).Append("</code></p>");
        if (requester is not null) {
            body.Append("<p>Signing in lets <code>").Append(E(requester))
                .Append("</code> act as you in Tactical RMM. Continue only if you started this from your own MCP client.</p>");
        }
        if (error is not null) {
            body.Append("<p class=\"error\" role=\"alert\">").Append(E(error)).Append("</p>");
        }

        if (settings.SsoEnabled && SignInEndpoints.SsoAvailable(config)) {
            if (providers.Count > 0) {
                body.Append("<div class=\"actions\">");
                foreach (var provider in providers) {
                    body.Append("<a class=\"btn\" href=\"").Append(E(SignInEndpoints.SsoStartUrl(config, state, provider.Id)))
                        .Append("\">Sign in with ").Append(E(provider.Name)).Append("</a>");
                }
                body.Append("</div>");
            } else if (ssoProblem is not null) {
                body.Append("<p class=\"warn\">SSO unavailable: ").Append(E(ssoProblem)).Append("</p>");
            } else if (error is not null) {
                body.Append("<p><a href=\"").Append(E(SignInEndpoints.SignInUrl(config, state))).Append("\">Use SSO instead</a></p>");
            }
        }

        if (settings.LocalEnabled) {
            if (settings.SsoEnabled && providers.Count > 0) {
                body.Append("<p class=\"muted divider\">Or sign in with a Tactical RMM account</p>");
            }
            body.Append("<form method=\"post\" action=\"").Append(E(AppConfigRuntime.ResolveAuthBaseUrl(config) + "/signin/local")).Append("\">")
                .Append("<input type=\"hidden\" name=\"state\" value=\"").Append(E(state)).Append("\">")
                .Append("<label>Username<input name=\"username\" autocomplete=\"username\" required></label>")
                .Append("<label>Password<input name=\"password\" type=\"password\" autocomplete=\"current-password\" required></label>")
                .Append("<label>Two-factor code<input name=\"totp\" inputmode=\"numeric\" autocomplete=\"one-time-code\" pattern=\"[0-9]{6}\" required></label>")
                .Append("<button class=\"btn\" type=\"submit\">Sign in</button></form>");
        }

        if (!settings.LocalEnabled && providers.Count == 0) {
            body.Append("<p class=\"warn\">No sign-in method is available. Check TRMM_AUTH_METHODS and the SSO settings.</p>");
        }
        return PageLayout.Html(config, "Sign in to Tactical RMM", body.ToString());
    }

    internal static IResult Consent(AppConfig config, string state, string nonce, string requester, string principal) {
        var body = new StringBuilder("<h1>Allow access to Tactical RMM?</h1>");
        body.Append("<p class=\"muted\"><code>").Append(E(config.TacticalRmm.Url)).Append("</code></p>");
        body.Append("<p>You signed in as <code>").Append(E(principal)).Append("</code>. Allowing lets <code>")
            .Append(E(requester)).Append("</code> act as you in Tactical RMM. Allow only if you started this from your own MCP client just now.</p>");
        body.Append("<form method=\"post\" action=\"").Append(E(config.TacticalRmm.SsoBaseUrl + "/continue")).Append("\">")
            .Append("<input type=\"hidden\" name=\"state\" value=\"").Append(E(state)).Append("\">")
            .Append("<input type=\"hidden\" name=\"nonce\" value=\"").Append(E(nonce)).Append("\">")
            .Append("<div class=\"actions\"><button class=\"btn\" type=\"submit\" name=\"decision\" value=\"allow\">Allow access</button>")
            .Append("<button class=\"btn secondary\" type=\"submit\" name=\"decision\" value=\"cancel\">Cancel</button></div></form>");
        return PageLayout.Html(config, "Allow access to Tactical RMM", body.ToString());
    }

    internal static IResult Expired(AppConfig config) => PageLayout.Html(config, "Sign-in expired",
        "<h1>This sign-in link has expired</h1><p>Start again from your MCP client (reconnect the Tactical RMM connector).</p>",
        StatusCodes.Status400BadRequest);

    internal static IResult Failed(AppConfig config, string message, string? retryUrl) {
        var body = new StringBuilder("<h1>Tactical RMM sign-in failed</h1>");
        body.Append("<p class=\"error\" role=\"alert\">").Append(E(message)).Append("</p>");
        body.Append(retryUrl is null
            ? "<p>Start again from your MCP client.</p>"
            : $"<p><a class=\"btn\" href=\"{E(retryUrl)}\">Try again</a></p>");
        body.Append("<p class=\"muted\"><code>").Append(E(config.TacticalRmm.Url)).Append("</code></p>");
        return PageLayout.Html(config, "Sign-in failed", body.ToString(), StatusCodes.Status400BadRequest);
    }

    private static string E(string value) => WebUtility.HtmlEncode(value);
}
