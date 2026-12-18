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
        body.Append("<p class=\"muted\">").Append(E(settings.Url)).Append("</p>");
        if (requester is not null) {
            body.Append("<p class=\"consent\">Signing in lets <strong>").Append(E(requester))
                .Append("</strong> act as you in Tactical RMM. Continue only if you started this from your own MCP client.</p>");
        }
        if (error is not null) {
            body.Append("<p class=\"error\">").Append(E(error)).Append("</p>");
        }

        if (settings.SsoEnabled && SignInEndpoints.SsoAvailable(config)) {
            if (providers.Count > 0) {
                body.Append("<div class=\"sso\">");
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
                body.Append("<p class=\"divider\">or with a Tactical RMM account</p>");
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
        return Html("Sign in — Tactical RMM", body.ToString());
    }

    internal static IResult Consent(AppConfig config, string state, string nonce, string requester, string principal) {
        var body = new StringBuilder("<h1>Allow access to Tactical RMM?</h1>");
        body.Append("<p class=\"muted\">").Append(E(config.TacticalRmm.Url)).Append("</p>");
        body.Append("<p class=\"consent\">You signed in as <strong>").Append(E(principal)).Append("</strong>. Allowing lets <strong>")
            .Append(E(requester)).Append("</strong> act as you in Tactical RMM. Allow only if you started this from your own MCP client just now.</p>");
        body.Append("<form method=\"post\" action=\"").Append(E(config.TacticalRmm.SsoBaseUrl + "/continue")).Append("\">")
            .Append("<input type=\"hidden\" name=\"state\" value=\"").Append(E(state)).Append("\">")
            .Append("<input type=\"hidden\" name=\"nonce\" value=\"").Append(E(nonce)).Append("\">")
            .Append("<button class=\"btn\" type=\"submit\" name=\"decision\" value=\"allow\">Allow</button>")
            .Append("<button class=\"btn secondary\" type=\"submit\" name=\"decision\" value=\"cancel\">Cancel</button></form>");
        return Html("Allow access — Tactical RMM", body.ToString());
    }

    internal static IResult Expired() => Html("Sign-in expired",
        "<h1>This sign-in link has expired</h1><p>Start again from your MCP client (reconnect the Tactical RMM connector).</p>",
        StatusCodes.Status400BadRequest);

    internal static IResult Failed(AppConfig config, string message, string? retryUrl) {
        var body = new StringBuilder("<h1>Tactical RMM sign-in failed</h1>");
        body.Append("<p class=\"error\">").Append(E(message)).Append("</p>");
        body.Append(retryUrl is null
            ? "<p>Start again from your MCP client.</p>"
            : $"<p><a class=\"btn\" href=\"{E(retryUrl)}\">Try again</a></p>");
        body.Append("<p class=\"muted\">").Append(E(config.TacticalRmm.Url)).Append("</p>");
        return Html("Sign-in failed", body.ToString(), StatusCodes.Status400BadRequest);
    }

    private static string E(string value) => WebUtility.HtmlEncode(value);

    private static IResult Html(string title, string body, int status = StatusCodes.Status200OK) =>
        Results.Content($$"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
              <meta charset="utf-8" />
              <meta name="viewport" content="width=device-width, initial-scale=1" />
              <meta name="referrer" content="no-referrer" />
              <title>{{WebUtility.HtmlEncode(title)}}</title>
              <style>
                body { font-family: system-ui, sans-serif; max-width: 26rem; margin: 4rem auto; padding: 0 1rem; color: #1a1a1a; line-height: 1.5; }
                h1 { font-size: 1.35rem; }
                .btn { display: block; width: 100%; box-sizing: border-box; margin: 0.5rem 0; padding: 0.65rem 1rem; background: #2563eb; color: #fff; text-align: center; text-decoration: none; border: 0; border-radius: 6px; font-size: 1rem; cursor: pointer; }
                .btn.secondary { background: #e5e7eb; color: #1a1a1a; }
                label { display: block; margin: 0.75rem 0 0.25rem; font-size: 0.9rem; }
                input { display: block; width: 100%; box-sizing: border-box; margin-top: 0.25rem; padding: 0.5rem; font-size: 1rem; border: 1px solid #bbb; border-radius: 6px; }
                .muted { color: #555; font-size: 0.9rem; }
                .divider { color: #555; text-align: center; margin: 1.5rem 0 0.5rem; }
                .error { color: #b91c1c; }
                .warn { color: #9a3412; }
              </style>
            </head>
            <body>{{body}}</body>
            </html>
            """, "text/html; charset=utf-8", Encoding.UTF8, status);
}
