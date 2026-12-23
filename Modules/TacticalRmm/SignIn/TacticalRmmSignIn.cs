using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using TacticalRmmMcp.Modules.Common.Models;
using TacticalRmmMcp.Modules.TacticalRmm.Services;

namespace TacticalRmmMcp.Modules.TacticalRmm.SignIn;

internal sealed record SsoProvider(string Id, string Name);

internal sealed record SsoStart(string ProviderRedirectUrl, string SessionId, string CsrfToken);

internal sealed record TacticalRmmLogin(string Credential, long ExpiresAt, string Principal);

internal sealed class TacticalRmmSignInException : Exception {
    public TacticalRmmSignInException() {
    }

    public TacticalRmmSignInException(string message) : base(message) {
    }

    public TacticalRmmSignInException(string message, Exception innerException) : base(message, innerException) {
    }

    public TacticalRmmSignInException(string message, string? code) : base(message) {
        Code = code;
    }

    public string? Code { get; }
}

/// <summary>
/// Drives Tactical RMM's own sign-in endpoints server-side: the allauth headless SSO redirect and the
/// knox token exchange for an SSO session, and the local username/password/TOTP login.
/// </summary>
internal sealed class TacticalRmmSignIn {
    internal const string HttpClientName = "tacticalrmm-signin";

    internal const string ConfigPath = "/_allauth/browser/v1/config/";
    internal const string ProviderRedirectPath = "/_allauth/browser/v1/auth/provider/redirect/";
    internal const string SsoTokenPath = "/accounts/ssoproviders/token/";
    internal const string CheckCredsPath = "/v2/checkcreds/";
    internal const string LoginPath = "/v2/login/";
    internal const string LogoutPath = "/logout/";

    private readonly TacticalRmmSettings _settings;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly TimeProvider _time;
    private readonly ILogger<TacticalRmmSignIn> _logger;

    public TacticalRmmSignIn(
        TacticalRmmSettings settings, IHttpClientFactory httpClientFactory, ILogger<TacticalRmmSignIn> logger, TimeProvider? time = null) {
        _settings = settings;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    internal static HttpMessageHandler CreateHandler() => new SocketsHttpHandler {
        AllowAutoRedirect = false,
        UseCookies = false
    };

    private HttpClient Client => _httpClientFactory.CreateClient(HttpClientName);

    private string Api(string path) => _settings.Url.TrimEnd('/') + path;

    public async Task<IReadOnlyList<SsoProvider>> GetProvidersAsync(CancellationToken cancellationToken) {
        var (providers, _) = await ReadConfigAsync(cancellationToken).ConfigureAwait(false);
        return providers;
    }

    public async Task<SsoStart> StartSsoAsync(string providerId, string callbackUrl, CancellationToken cancellationToken) {
        var (providers, csrf) = await ReadConfigAsync(cancellationToken).ConfigureAwait(false);
        if (!providers.Any(p => string.Equals(p.Id, providerId, StringComparison.Ordinal))) {
            throw new TacticalRmmSignInException(
                providers.Count == 0
                    ? "Tactical RMM reports no SSO providers. Turn on SSO under Settings > Global Settings > SSO and add a provider."
                    : $"Tactical RMM has no SSO provider '{providerId}'.",
                "unknown_provider");
        }
        if (string.IsNullOrEmpty(csrf)) {
            throw new TacticalRmmSignInException("Tactical RMM did not issue a CSRF cookie for the SSO redirect.", "no_csrf");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, Api(ProviderRedirectPath)) {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> {
                ["provider"] = providerId,
                ["callback_url"] = callbackUrl,
                ["process"] = "login",
                ["csrfmiddlewaretoken"] = csrf
            })
        };
        AddBrowserHeaders(request, (_settings.CsrfCookieName, csrf));

        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        var location = response.Headers.Location;
        if (response.StatusCode is not (HttpStatusCode.Found or HttpStatusCode.SeeOther) || location is null) {
            _logger.LogWarning("SSO redirect rejected by Tactical RMM | status={Status}", (int)response.StatusCode);
            throw new TacticalRmmSignInException(
                (int)response.StatusCode == 403
                    ? "Tactical RMM refused the SSO redirect (CSRF check failed). Check that TRMM_URL is the API host Tactical RMM serves."
                    : $"Tactical RMM refused the SSO redirect ({(int)response.StatusCode}).",
                "redirect_failed");
        }

        var target = location.IsAbsoluteUri ? location : new Uri(new Uri(_settings.Url), location);
        if (QueryValue(target, "error") is { } error) {
            throw new TacticalRmmSignInException(DescribeAllauthError(error), error);
        }

        var session = ReadSetCookie(response, _settings.SessionCookieName)
            ?? throw new TacticalRmmSignInException("Tactical RMM started the SSO redirect without a session cookie.", "no_session");

        return new SsoStart(target.AbsoluteUri, session, csrf);
    }

    public async Task<TacticalRmmLogin> ExchangeSsoSessionAsync(string sessionId, string csrfToken, CancellationToken cancellationToken) {
        using var request = new HttpRequestMessage(HttpMethod.Post, Api(SsoTokenPath)) {
            Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json")
        };
        AddBrowserHeaders(request, (_settings.SessionCookieName, sessionId), (_settings.CsrfCookieName, csrfToken));
        request.Headers.Add("X-CSRFToken", csrfToken);

        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) {
            _logger.LogWarning("SSO token exchange rejected by Tactical RMM | status={Status}", (int)response.StatusCode);
            throw new TacticalRmmSignInException(
                response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized
                    ? "Tactical RMM has no signed-in SSO session for this browser. The session cookie did not reach this server: " +
                      "check that it is served from a host under the Tactical RMM root domain (see TRMM_SSO_BASE_URL)."
                    : $"Tactical RMM SSO token exchange failed ({(int)response.StatusCode}).",
                "exchange_failed");
        }

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var token = String(root, "token") ?? throw new TacticalRmmSignInException("Tactical RMM returned no token.", "exchange_failed");
        var username = String(root, "username") ?? "unknown";
        var provider = String(root, "provider");
        return new TacticalRmmLogin(
            TacticalRmmCredential.Knox(token),
            ExpiryMs(String(root, "expiry")),
            provider is null ? username : $"{username} ({provider})");
    }

    /// <summary>Local sign-in. Tactical RMM issues a dashboard token only after TOTP, so users without TOTP are refused.</summary>
    public async Task<TacticalRmmLogin> LocalLoginAsync(string username, string password, string? totp, CancellationToken cancellationToken) {
        var creds = new Dictionary<string, string> { ["username"] = username, ["password"] = password };
        using (var check = await PostJsonAsync(CheckCredsPath, creds, cancellationToken).ConfigureAwait(false)) {
            if (!check.Ok) {
                throw new TacticalRmmSignInException("Tactical RMM rejected the username or password.", "bad_credentials");
            }
            if (Bool(check.Body, "totp") != true) {
                if (String(check.Body, "token") is { } setupToken) {
                    await LogoutAsync(TacticalRmmCredential.Knox(setupToken), cancellationToken).ConfigureAwait(false);
                }
                throw new TacticalRmmSignInException(
                    "This Tactical RMM user has no two-factor (TOTP) set up. Sign in to the Tactical RMM web UI once to set it up, then try again.",
                    "totp_not_setup");
            }
        }
        if (string.IsNullOrWhiteSpace(totp)) {
            throw new TacticalRmmSignInException("Enter the six-digit code from your authenticator app.", "totp_required");
        }

        creds["twofactor"] = totp.Trim();
        using var login = await PostJsonAsync(LoginPath, creds, cancellationToken).ConfigureAwait(false);
        if (!login.Ok || String(login.Body, "token") is not { } token) {
            throw new TacticalRmmSignInException("Tactical RMM rejected the two-factor code.", "bad_totp");
        }
        return new TacticalRmmLogin(TacticalRmmCredential.Knox(token), ExpiryMs(String(login.Body, "expiry")), username);
    }

    /// <summary>Revokes a knox token. API keys are left alone; they are managed in Tactical RMM.</summary>
    public async Task LogoutAsync(string credential, CancellationToken cancellationToken) {
        if (TacticalRmmCredential.IsApiKey(credential)) {
            return;
        }
        try {
            using var request = new HttpRequestMessage(HttpMethod.Post, Api(LogoutPath));
            TacticalRmmCredential.Apply(request, credential);
            using var response = await Client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            _logger.LogDebug("Tactical RMM logout | status={Status}", (int)response.StatusCode);
        } catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested)) {
            _logger.LogWarning("Tactical RMM logout failed | error={Error}", ex.GetType().Name);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
        try {
            return await Client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        } catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested)) {
            _logger.LogWarning("Tactical RMM didn't answer during sign-in | path={Path} error={Error}", request.RequestUri?.AbsolutePath, ex.GetType().Name);
            throw new TacticalRmmSignInException("Tactical RMM didn't answer. Check that it's running and reachable, then try again.", "unreachable");
        }
    }

    private async Task<(IReadOnlyList<SsoProvider> Providers, string? Csrf)> ReadConfigAsync(CancellationToken cancellationToken) {
        using var request = new HttpRequestMessage(HttpMethod.Get, Api(ConfigPath));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) {
            throw new TacticalRmmSignInException("This Tactical RMM server does not serve SSO (TRMM_DISABLE_SSO is set).", "sso_unavailable");
        }
        if (!response.IsSuccessStatusCode) {
            throw new TacticalRmmSignInException($"Tactical RMM SSO config request failed ({(int)response.StatusCode}).", "sso_unavailable");
        }
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var providers = new List<SsoProvider>();
        using (var doc = JsonDocument.Parse(body)) {
            if (doc.RootElement.TryGetProperty("data", out var data) &&
                data.TryGetProperty("socialaccount", out var social) &&
                social.TryGetProperty("providers", out var list) &&
                list.ValueKind == JsonValueKind.Array) {
                foreach (var item in list.EnumerateArray()) {
                    if (String(item, "id") is { } id) {
                        providers.Add(new SsoProvider(id, String(item, "name") ?? id));
                    }
                }
            }
        }
        return (providers, ReadSetCookie(response, _settings.CsrfCookieName));
    }

    private async Task<JsonReply> PostJsonAsync(string path, object body, CancellationToken cancellationToken) {
        using var request = new HttpRequestMessage(HttpMethod.Post, Api(path)) {
            Content = JsonContent.Create(body)
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        JsonDocument doc;
        try {
            doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(text) ? "null" : text);
        } catch (JsonException) {
            doc = JsonDocument.Parse("null");
        }
        if ((int)response.StatusCode == 429) {
            doc.Dispose();
            throw new TacticalRmmSignInException("Tactical RMM is throttling sign-in attempts. Wait a minute and try again.", "throttled");
        }
        if ((int)response.StatusCode >= 500) {
            doc.Dispose();
            throw new TacticalRmmSignInException("Tactical RMM had an error. Check that it's running, then try again.", "upstream_error");
        }
        return new JsonReply(response.IsSuccessStatusCode, doc);
    }

    // Django's CSRF check wants an Origin (or Referer) it trusts; the API origin is always in CSRF_TRUSTED_ORIGINS.
    private void AddBrowserHeaders(HttpRequestMessage request, params (string Name, string Value)[] cookies) {
        request.Headers.Add("Origin", _settings.ApiOrigin);
        request.Headers.Referrer = new Uri(_settings.ApiOrigin + "/");
        request.Headers.Add("Cookie", string.Join("; ", cookies.Select(c => $"{c.Name}={c.Value}")));
    }

    internal static string? ReadSetCookie(HttpResponseMessage response, string name) {
        if (!response.Headers.TryGetValues("Set-Cookie", out var values)) {
            return null;
        }
        foreach (var header in values) {
            var pair = header.Split(';', 2)[0];
            var eq = pair.IndexOf('=', StringComparison.Ordinal);
            if (eq > 0 && string.Equals(pair[..eq].Trim(), name, StringComparison.Ordinal)) {
                var value = pair[(eq + 1)..].Trim().Trim('"');
                return value.Length == 0 ? null : value;
            }
        }
        return null;
    }

    internal static string? QueryValue(Uri uri, string key) {
        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        return string.IsNullOrEmpty(query[key]) ? null : query[key];
    }

    internal static string DescribeAllauthError(string error) => error switch {
        "invalid_url" =>
            "Tactical RMM refused the SSO callback URL: its host isn't in Tactical RMM's ALLOWED_HOSTS. " +
            "Add the host of TRMM_SSO_BASE_URL to ALLOWED_HOSTS in Tactical RMM's local_settings.py, or serve the /sso routes from the API host.",
        "signup_closed" => "Tactical RMM refused to create a user for this SSO account (signup closed or the sponsorship code is invalid).",
        "permission_denied" => "Tactical RMM denied this SSO sign-in.",
        "cancelled" => "The SSO sign-in was cancelled.",
        _ => $"Tactical RMM SSO sign-in failed ({error})."
    };

    private long ExpiryMs(string? expiry) {
        if (expiry is not null && DateTimeOffset.TryParse(expiry, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)) {
            return at.ToUnixTimeMilliseconds();
        }
        return _time.GetUtcNow().Add(_settings.KnoxTokenTtl).ToUnixTimeMilliseconds();
    }

    private static string? String(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool? Bool(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            ? value.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null }
            : null;

    private sealed class JsonReply(bool ok, JsonDocument doc) : IDisposable {
        public bool Ok { get; } = ok;
        public JsonElement Body => doc.RootElement;
        public void Dispose() => doc.Dispose();
    }
}
