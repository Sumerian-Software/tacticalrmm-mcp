using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Mvc;
using TacticalRmmMcp.Modules.Authentication.Models;
using TacticalRmmMcp.Modules.Authentication.Services;
using TacticalRmmMcp.Modules.Common.Models;
using TacticalRmmMcp.Modules.Common.Security;

namespace TacticalRmmMcp.Modules.Authentication.Endpoints;

/// <summary>
/// OAuth 2.1 authorization endpoint.
/// Requires client_id (DCR-issued) and exact-match redirect_uri.
/// </summary>
internal static class AuthorizeEndpoint {
    public static void MapAuthorize(this IEndpointRouteBuilder app) {
        app.MapGet("/authorize", Authorize)
            .RequireRateLimiting("oauth");
    }

    private static IResult Authorize(
        AppConfig config,
        ClientRegistrationStore clientStore,
        IOAuthFlowStore flowStore,
        ILogger<AuthorizeMarker> logger,
        [FromQuery] string? client_id,
        [FromQuery] string? redirect_uri,
        [FromQuery] string? code_challenge,
        [FromQuery] string? code_challenge_method,
        [FromQuery] string? state,
        [FromQuery] string? resource) {
        if (string.IsNullOrEmpty(client_id) ||
            string.IsNullOrEmpty(redirect_uri) ||
            string.IsNullOrEmpty(code_challenge)) {
            return Results.BadRequest(new {
                error = "invalid_request",
                error_description = "Missing client_id, redirect_uri or code_challenge"
            });
        }

        if (!OAuthResourceValidation.IsValid(config, resource)) {
            logger.LogWarning("Authorize rejected — invalid resource | resource={Resource}",
                LogValue.Clean(resource));
            return Results.BadRequest(new {
                error = "invalid_target",
                error_description = "Requested resource is not supported by this authorization server"
            });
        }

        // Enforce S256 explicitly. RFC 7636: default is "plain" which we must reject.
        var method = code_challenge_method ?? "plain";
        if (!string.Equals(method, "S256", StringComparison.Ordinal)) {
            logger.LogWarning("Authorize rejected — non-S256 challenge method | method={Method} client={ClientId}",
                method, SecretRedactor.Hint(client_id));
            return Results.BadRequest(new {
                error = "invalid_request",
                error_description = "code_challenge_method must be S256"
            });
        }

        if (!Uri.TryCreate(redirect_uri, UriKind.Absolute, out var parsedRedirect) ||
            (parsedRedirect.Scheme != "https" && parsedRedirect.Scheme != "http")) {
            return Results.BadRequest(new {
                error = "invalid_request", error_description = "redirect_uri must be a valid absolute URL"
            });
        }
        // Allow http only for loopback (RFC 8252)
        if (parsedRedirect.Scheme == "http" && !parsedRedirect.IsLoopback) {
            return Results.BadRequest(new {
                error = "invalid_request", error_description = "redirect_uri must be HTTPS (http allowed only for loopback)"
            });
        }

        var registered = clientStore.Get(client_id);
        if (registered is null) {
            logger.LogWarning("Authorize rejected — unknown client | client={ClientId}",
                SecretRedactor.Hint(client_id));
            return Results.BadRequest(new {
                error = "invalid_client", error_description = "Unknown client_id — register first via /register"
            });
        }

        if (!clientStore.ValidateRedirectUri(client_id, redirect_uri)) {
            logger.LogWarning("Authorize rejected — redirect_uri mismatch | client={ClientId}",
                SecretRedactor.Hint(client_id));
            return Results.BadRequest(new {
                error = "invalid_request",
                error_description = "redirect_uri does not match a registered URI"
            });
        }

        var allowlist = DcrRedirectUriAllowlist.Resolve();
        if (allowlist.Enabled && !allowlist.AllowedUris.Contains(RedirectUriNormalizer.Normalize(redirect_uri))) {
            logger.LogWarning("Authorize rejected — redirect_uri not in MCP_DCR_ALLOWED_REDIRECT_URIS | client={ClientId}",
                SecretRedactor.Hint(client_id));
            return Results.BadRequest(new {
                error = "invalid_request",
                error_description = "redirect_uri is not allowed by MCP_DCR_ALLOWED_REDIRECT_URIS policy"
            });
        }

        flowStore.CleanExpiredEntries();

        var clientCode = Convert.ToHexString(RandomNumberGenerator.GetBytes(16))
            .ToLower(CultureInfo.InvariantCulture);
        var signInState = SignInEndpoints.NewState();

        flowStore.AddPending(signInState, new PendingAuth {
            ClientRedirectUri = RedirectUriNormalizer.Normalize(redirect_uri),
            ClientState = state,
            ClientCodeChallenge = code_challenge,
            ClientCode = clientCode,
            ClientId = client_id,
            Resource = OAuthResourceValidation.BindResource(config, resource),
            Expires = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + SignInEndpoints.PendingLifetimeMs
        });

        logger.LogInformation("Authorize OK | client={ClientId} state={StateHint}",
            SecretRedactor.Hint(client_id), SecretRedactor.Hint(signInState));
        return Results.Redirect(SignInEndpoints.SignInUrl(config, signInState));
    }

    /// <summary>Marker class for ILogger&lt;T&gt; categorization.</summary>
    internal sealed class AuthorizeMarker { }
}
