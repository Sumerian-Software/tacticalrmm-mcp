using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using TacticalRmmMcp.Modules.Authentication.Models;
using TacticalRmmMcp.Modules.Authentication.Services;
using TacticalRmmMcp.Modules.Common.Models;
using TacticalRmmMcp.Modules.Common.Security;
using TacticalRmmMcp.Modules.TacticalRmm.SignIn;

namespace TacticalRmmMcp.Modules.Authentication.Endpoints;

/// <summary>
/// Browser sign-in to Tactical RMM: a chooser page, the local username/password/TOTP form, and the SSO
/// round trip. For SSO this server starts Tactical RMM's allauth redirect itself, hands the browser the
/// resulting session cookie (scoped to Tactical RMM's cookie domain), and on the callback trades the
/// signed-in session for a knox token.
/// </summary>
internal static class SignInEndpoints {
    internal const long PendingLifetimeMs = 10 * 60 * 1000;

    public static void MapSignIn(this IEndpointRouteBuilder app) {
        app.MapGet("/signin", Page).RequireRateLimiting("oauth");
        app.MapPost("/signin/local", Local).DisableAntiforgery().RequireRateLimiting(LocalSignInRateLimitPolicy);
        app.MapGet("/sso/start", SsoStart).RequireRateLimiting("oauth");
        app.MapGet("/sso/callback", SsoCallback).RequireRateLimiting("oauth");
        app.MapPost("/sso/continue", SsoContinue).DisableAntiforgery().RequireRateLimiting("oauth");
    }

    internal const string ConsentCookieName = "trmm_mcp_consent";

    private static string NonceHash(string nonce) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(nonce)));

    internal static string NewState() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLower(CultureInfo.InvariantCulture);

    internal static string SignInUrl(AppConfig config, string state) =>
        $"{AppConfigRuntime.ResolveAuthBaseUrl(config)}/signin?state={Uri.EscapeDataString(state)}";

    internal static string SsoStartUrl(AppConfig config, string state, string provider) =>
        $"{config.TacticalRmm.SsoBaseUrl}/start?state={Uri.EscapeDataString(state)}&provider={Uri.EscapeDataString(provider)}";

    internal static string SsoCallbackUrl(AppConfig config, string state) =>
        $"{config.TacticalRmm.SsoBaseUrl}/callback?state={Uri.EscapeDataString(state)}";

    private static async Task<IResult> Page(
        AppConfig config,
        IOAuthFlowStore flowStore,
        TacticalRmmSignIn signIn,
        ILogger<SignInMarker> logger,
        [FromQuery] string? state,
        CancellationToken cancellationToken) {
        if (!TryPeek(flowStore, state, out var pending)) {
            return SignInPages.Expired(config);
        }
        var settings = config.TacticalRmm;
        IReadOnlyList<SsoProvider> providers = [];
        string? ssoProblem = null;
        if (settings.SsoEnabled && SsoAvailable(config)) {
            if (settings.SsoProvider is { } fixedProvider) {
                providers = [new SsoProvider(fixedProvider, fixedProvider)];
            } else {
                try {
                    providers = await signIn.GetProvidersAsync(cancellationToken).ConfigureAwait(false);
                } catch (Exception ex) when (ex is TacticalRmmSignInException or HttpRequestException or System.Text.Json.JsonException) {
                    logger.LogWarning("Could not list Tactical RMM SSO providers | error={Error}", ex.Message);
                    ssoProblem = ex is TacticalRmmSignInException ? ex.Message : "Tactical RMM could not be reached to list SSO providers.";
                }
            }
        }
        return SignInPages.Chooser(config, state!, providers, ssoProblem, error: null, Requester(pending));
    }

    /// <summary>Where the sign-in will hand its access: shown so a user can spot a sign-in link someone else started.</summary>
    internal static string Requester(PendingAuth pending) =>
        Uri.TryCreate(pending.ClientRedirectUri, UriKind.Absolute, out var uri) ? uri.Authority : pending.ClientRedirectUri;

    private static async Task<IResult> Local(
        AppConfig config,
        LocalSignInThrottle throttle,
        IOAuthFlowStore flowStore,
        ITokenStore tokenStore,
        TacticalRmmSignIn signIn,
        ILogger<SignInMarker> logger,
        [FromForm] string? state,
        [FromForm] string? username,
        [FromForm] string? password,
        [FromForm] string? totp,
        CancellationToken cancellationToken) {
        if (!config.TacticalRmm.LocalEnabled) {
            return Results.NotFound();
        }
        if (!TryTake(flowStore, state, out var pending)) {
            return SignInPages.Expired(config);
        }
        var requester = Requester(pending);
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password)) {
            flowStore.AddPending(state!, pending);
            return SignInPages.Chooser(config, state!, [], null, "Enter your Tactical RMM username and password.", requester);
        }
        var user = username.Trim();
        if (!throttle.TryReserve(user)) {
            logger.LogWarning("Local sign-in throttled for a username | state={StateHint}", SecretRedactor.Hint(state));
            flowStore.AddPending(state!, pending);
            return SignInPages.Chooser(config, state!, [], null,
                "Too many failed sign-ins for this username. Wait 15 minutes and try again.", requester);
        }
        try {
            var login = await signIn.LocalLoginAsync(user, password, totp, cancellationToken).ConfigureAwait(false);
            throttle.Succeeded(user);
            logger.LogInformation("Local sign-in OK | state={StateHint}", SecretRedactor.Hint(state));
            return await SignInCompletion.CompleteAsync(pending, login, tokenStore, flowStore, logger).ConfigureAwait(false);
        } catch (TacticalRmmSignInException ex) {
            logger.LogWarning("Local sign-in refused | code={Code}", ex.Code);
            // Only a wrong password or code is a guess; a Tactical RMM throttle or missing TOTP must not lock the user out.
            if (ex.Code is not ("bad_credentials" or "bad_totp")) {
                throttle.Refund(user);
                flowStore.AddPending(state!, pending);
                return SignInPages.Chooser(config, state!, [], null, ex.Message, requester);
            }
            var next = AfterFailedAttempt(pending);
            if (next.FailedAttempts >= MaxLocalAttempts) {
                return SignInPages.Failed(config, "Too many failed attempts for this sign-in. Start again from your MCP client.", null);
            }
            flowStore.AddPending(state!, next);
            return SignInPages.Chooser(config, state!, [], null, ex.Message, requester);
        } catch (HttpRequestException) {
            throttle.Refund(user);
            flowStore.AddPending(state!, pending);
            return SignInPages.Chooser(config, state!, [], null, "Tactical RMM could not be reached. Try again.", requester);
        }
    }

    private static async Task<IResult> SsoStart(
        HttpContext http,
        AppConfig config,
        IOAuthFlowStore flowStore,
        TacticalRmmSignIn signIn,
        ILogger<SignInMarker> logger,
        [FromQuery] string? state,
        [FromQuery] string? provider,
        CancellationToken cancellationToken) {
        if (!config.TacticalRmm.SsoEnabled || !SsoAvailable(config)) {
            return Results.NotFound();
        }
        if (string.IsNullOrWhiteSpace(provider)) {
            return Results.BadRequest("provider is required");
        }
        if (!TryTake(flowStore, state, out var pending)) {
            return SignInPages.Expired(config);
        }

        SsoStart start;
        try {
            start = await signIn.StartSsoAsync(provider, SsoCallbackUrl(config, state!), cancellationToken).ConfigureAwait(false);
        } catch (Exception ex) when (ex is TacticalRmmSignInException or HttpRequestException or System.Text.Json.JsonException) {
            logger.LogWarning("SSO start failed | code={Code}", (ex as TacticalRmmSignInException)?.Code ?? ex.GetType().Name);
            flowStore.AddPending(state!, pending);
            return SignInPages.Failed(config, ex is TacticalRmmSignInException ? ex.Message : "Tactical RMM could not be reached.", SignInUrl(config, state!));
        }

        flowStore.AddPending(state!, Copy(pending, start.CsrfToken, pending.FailedAttempts));
        http.Response.Cookies.Append(config.TacticalRmm.SessionCookieName, start.SessionId, SessionCookie(config));
        logger.LogInformation("SSO start OK | provider={Provider} state={StateHint}", LogValue.Clean(provider), SecretRedactor.Hint(state));
        return Results.Redirect(start.ProviderRedirectUrl);
    }

    private static async Task<IResult> SsoCallback(
        HttpContext http,
        AppConfig config,
        IOAuthFlowStore flowStore,
        ITokenStore tokenStore,
        TacticalRmmSignIn signIn,
        ILogger<SignInMarker> logger,
        [FromQuery] string? state,
        [FromQuery] string? error,
        CancellationToken cancellationToken) {
        if (!TryTake(flowStore, state, out var pending)) {
            return SignInPages.Expired(config);
        }
        var cookieName = config.TacticalRmm.SessionCookieName;
        var session = http.Request.Cookies[cookieName];
        http.Response.Cookies.Delete(cookieName, SessionCookie(config));

        if (!string.IsNullOrEmpty(error)) {
            logger.LogWarning("SSO callback reported an error | error={Error}", LogValue.Clean(error));
            return SignInPages.Failed(config, TacticalRmmSignIn.DescribeAllauthError(error), null);
        }
        if (string.IsNullOrEmpty(session) || string.IsNullOrEmpty(pending.UpstreamCsrfToken)) {
            logger.LogWarning("SSO callback without a Tactical RMM session cookie | state={StateHint}", SecretRedactor.Hint(state));
            return SignInPages.Failed(config,
                $"The Tactical RMM session cookie didn't reach this server. The /sso routes must be served from a host under {config.TacticalRmm.SsoCookieDomain} " +
                "that Tactical RMM lists in ALLOWED_HOSTS (see TRMM_SSO_BASE_URL and TRMM_SSO_COOKIE_DOMAIN).",
                null);
        }

        if (CookieCount(http.Request, cookieName) > 1) {
            logger.LogWarning("SSO callback with more than one Tactical RMM session cookie | state={StateHint}", SecretRedactor.Hint(state));
            return SignInPages.Failed(config,
                "More than one Tactical RMM session cookie reached this server, so the sign-in was stopped. Start again from your MCP client.", null);
        }

        try {
            var login = await signIn.ExchangeSsoSessionAsync(session, pending.UpstreamCsrfToken, cancellationToken).ConfigureAwait(false);
            logger.LogInformation("SSO sign-in OK | state={StateHint}", SecretRedactor.Hint(state));
            if (pending.IsDirectLogin) {
                return await SignInCompletion.CompleteAsync(pending, login, tokenStore, flowStore, logger).ConfigureAwait(false);
            }
            // A link straight to /sso/start skips /signin, so the user confirms here, after SSO, before any code is issued.
            var nonce = NewState();
            flowStore.AddPending(state!, WithSsoLogin(pending, login, NonceHash(nonce)));
            http.Response.Cookies.Append(ConsentCookieName, nonce, ConsentCookie(config));
            return SignInPages.Consent(config, state!, nonce, Requester(pending), login.Principal);
        } catch (Exception ex) when (ex is TacticalRmmSignInException or HttpRequestException or System.Text.Json.JsonException) {
            logger.LogWarning("SSO token exchange failed | code={Code}", (ex as TacticalRmmSignInException)?.Code ?? ex.GetType().Name);
            return SignInPages.Failed(config, ex is TacticalRmmSignInException ? ex.Message : "Tactical RMM could not be reached.", null);
        }
    }

    /// <summary>The SSO session cookie only reaches this server over the configured SSO base URL; stdio's localhost never does.</summary>
    internal static bool SsoAvailable(AppConfig config) =>
        Uri.TryCreate(config.TacticalRmm.SsoBaseUrl, UriKind.Absolute, out var uri) &&
        (uri.Host.Equals(config.TacticalRmm.SsoCookieDomain, StringComparison.OrdinalIgnoreCase) ||
         uri.Host.EndsWith("." + config.TacticalRmm.SsoCookieDomain, StringComparison.OrdinalIgnoreCase));

    private static async Task<IResult> SsoContinue(
        HttpContext http,
        AppConfig config,
        IOAuthFlowStore flowStore,
        ITokenStore tokenStore,
        TacticalRmmSignIn signIn,
        ILogger<SignInMarker> logger,
        [FromForm] string? state,
        [FromForm] string? nonce,
        [FromForm] string? decision,
        CancellationToken cancellationToken) {
        if (!TryTake(flowStore, state, out var pending) || pending.SsoCredential is not { } credential || pending.ConsentNonceHash is null) {
            return SignInPages.Expired(config);
        }
        var cookie = http.Request.Cookies[ConsentCookieName];
        http.Response.Cookies.Delete(ConsentCookieName, ConsentCookie(config));
        var confirmed = cookie is not null && nonce is not null
            && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(cookie), Encoding.ASCII.GetBytes(nonce))
            && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(NonceHash(cookie)), Encoding.ASCII.GetBytes(pending.ConsentNonceHash));
        if (!confirmed || decision != "allow") {
            logger.LogWarning("SSO sign-in not confirmed | reason={Reason} state={StateHint}",
                confirmed ? "declined" : "nonce", SecretRedactor.Hint(state));
            await TryLogoutAsync(signIn, credential, cancellationToken).ConfigureAwait(false);
            return SignInPages.Failed(config, confirmed
                ? "Sign-in cancelled. Nothing was given access."
                : "This confirmation didn't come from the browser that signed in. Start again from your MCP client.", null);
        }
        var login = new TacticalRmmLogin(credential, pending.SsoExpiresAt, pending.SsoPrincipal ?? "");
        return await SignInCompletion.CompleteAsync(pending, login, tokenStore, flowStore, logger).ConfigureAwait(false);
    }

    private static async Task TryLogoutAsync(TacticalRmmSignIn signIn, string credential, CancellationToken cancellationToken) {
        try {
            await signIn.LogoutAsync(credential, cancellationToken).ConfigureAwait(false);
        } catch (Exception ex) when (ex is TacticalRmmSignInException or HttpRequestException) {
        }
    }

    private static PendingAuth WithSsoLogin(PendingAuth p, TacticalRmmLogin login, string nonceHash) {
        var copy = Copy(p, p.UpstreamCsrfToken, p.FailedAttempts);
        return new PendingAuth {
            ClientRedirectUri = copy.ClientRedirectUri,
            ClientState = copy.ClientState,
            ClientCodeChallenge = copy.ClientCodeChallenge,
            ClientCode = copy.ClientCode,
            Expires = copy.Expires,
            IsDirectLogin = copy.IsDirectLogin,
            ClientId = copy.ClientId,
            Resource = copy.Resource,
            UpstreamCsrfToken = copy.UpstreamCsrfToken,
            FailedAttempts = copy.FailedAttempts,
            SsoCredential = login.Credential,
            SsoExpiresAt = login.ExpiresAt,
            SsoPrincipal = login.Principal,
            ConsentNonceHash = nonceHash
        };
    }

    private static CookieOptions ConsentCookie(AppConfig config) => new() {
        Path = Uri.TryCreate(config.TacticalRmm.SsoBaseUrl, UriKind.Absolute, out var sso) ? sso.AbsolutePath : "/sso",
        HttpOnly = true,
        Secure = config.TacticalRmm.SsoBaseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase),
        SameSite = SameSiteMode.Strict,
        IsEssential = true
    };

    internal static CookieOptions SessionCookie(AppConfig config) => new() {
        Domain = config.TacticalRmm.SsoCookieDomain,
        Path = "/",
        HttpOnly = true,
        Secure = config.TacticalRmm.SsoBaseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase),
        SameSite = SameSiteMode.Lax,
        IsEssential = true
    };

    private static bool TryPeek(IOAuthFlowStore flowStore, string? state, out PendingAuth pending) {
        if (!TryTake(flowStore, state, out pending)) {
            return false;
        }
        flowStore.AddPending(state!, pending);
        return true;
    }

    private static bool TryTake(IOAuthFlowStore flowStore, string? state, out PendingAuth pending) {
        pending = null!;
        if (string.IsNullOrEmpty(state) || !flowStore.TryRemovePending(state, out var found) || found is null) {
            return false;
        }
        if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() > found.Expires) {
            return false;
        }
        pending = found;
        return true;
    }

    internal const int MaxLocalAttempts = 5;
    internal const string LocalSignInRateLimitPolicy = "signin-local";

    // A sibling host on the cookie domain could plant its own session with a narrower Path, which browsers send first.
    internal static int CookieCount(HttpRequest request, string name) =>
        request.Headers.Cookie.SelectMany(h => (h ?? "").Split(';'))
            .Count(c => c.TrimStart().StartsWith(name + "=", StringComparison.OrdinalIgnoreCase));

    private static PendingAuth AfterFailedAttempt(PendingAuth p) => Copy(p, p.UpstreamCsrfToken, p.FailedAttempts + 1);

    private static PendingAuth Copy(PendingAuth p, string? csrf, int failedAttempts) => new() {
        ClientRedirectUri = p.ClientRedirectUri,
        ClientState = p.ClientState,
        ClientCodeChallenge = p.ClientCodeChallenge,
        ClientCode = p.ClientCode,
        Expires = p.Expires,
        IsDirectLogin = p.IsDirectLogin,
        ClientId = p.ClientId,
        Resource = p.Resource,
        UpstreamCsrfToken = csrf,
        FailedAttempts = failedAttempts,
        SsoCredential = p.SsoCredential,
        SsoExpiresAt = p.SsoExpiresAt,
        SsoPrincipal = p.SsoPrincipal,
        ConsentNonceHash = p.ConsentNonceHash
    };

    internal sealed class SignInMarker { }
}

internal static class SignInCompletion {
    internal static async Task<IResult> CompleteAsync(
        PendingAuth pending, TacticalRmmLogin login, ITokenStore tokenStore, IOAuthFlowStore flowStore, ILogger logger) {
        if (pending.IsDirectLogin) {
            var prior = await tokenStore.GetDefaultTokenAsync().ConfigureAwait(false);
            if (prior is not null) {
                await tokenStore.InvalidateSessionAsync(prior.SessionId).ConfigureAwait(false);
                logger.LogInformation("Direct login replaced prior session | prior={Hint}", SecretRedactor.Hint(prior.SessionId));
            }
            var issued = await tokenStore.CreateSessionAsync(login.Credential, string.Empty, login.ExpiresAt, login.Principal, desktop: true).ConfigureAwait(false);
            logger.LogInformation("Direct login OK | mcpToken={Hint}", SecretRedactor.Hint(issued.AccessToken));
            return Results.Redirect(pending.ClientRedirectUri);
        }

        flowStore.AddCompleted(pending.ClientCode, new CompletedAuth {
            AccessToken = login.Credential,
            RefreshToken = string.Empty,
            UpstreamExpiresAt = login.ExpiresAt,
            Principal = login.Principal,
            ClientCodeChallenge = pending.ClientCodeChallenge,
            ClientId = pending.ClientId,
            ClientRedirectUri = pending.ClientRedirectUri,
            Resource = pending.Resource,
            Expires = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + SignInEndpoints.PendingLifetimeMs
        });

        var redirectUri = new UriBuilder(pending.ClientRedirectUri);
        var query = System.Web.HttpUtility.ParseQueryString(redirectUri.Query);
        query["code"] = pending.ClientCode;
        if (!string.IsNullOrEmpty(pending.ClientState)) {
            query["state"] = pending.ClientState;
        }
        redirectUri.Query = query.ToString();

        logger.LogInformation("Sign-in complete | client={ClientId} codeHint={CodeHint}",
            SecretRedactor.Hint(pending.ClientId), SecretRedactor.Hint(pending.ClientCode));
        return Results.Redirect(redirectUri.ToString());
    }
}
