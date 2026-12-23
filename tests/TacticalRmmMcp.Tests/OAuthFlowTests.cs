using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using TacticalRmmMcp.Modules.Authentication.Endpoints;
using TacticalRmmMcp.Modules.Authentication.Services;
using TacticalRmmMcp.Modules.Common.Models;
using TacticalRmmMcp.Modules.Hosting;
using TacticalRmmMcp.Tests.TestDoubles;
using Xunit;

namespace TacticalRmmMcp.Tests;

[Collection("ProcessState")]
public sealed partial class OAuthFlowTests : IAsyncLifetime {
    private const string RedirectUri = "https://client.example/callback";
    private const string TrmmUrl = "https://api.example.com";
    private const string SsoBase = "https://mcp.example.com/sso";
    private const string Csrf = "csrf-token-123";
    private const string PreLoginSession = "pre-login-session";
    private const string SignedInSession = "signed-in-session";
    private const string IdpUrl = "https://login.idp.example/authorize?state=allauth-state";

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "tacticalrmm-mcp-oauth-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, string?> _priorEnv = [];
    private readonly bool _priorFallback = TokenStoreRuntime.DisableDefaultFallback;
    private readonly List<(HttpRequestMessage Request, string? Body)> _trmmRequests = [];
    private readonly ManualTimeProvider _clock = new();
    private string? _redirectError;
    private bool _totpSetUp = true;
    private Exception? _unreachable;
    private bool _throttle;
    private int _knoxIssued;
    private bool _badGateway;
    private WebApplication? _app;
    private HttpClient _client = null!;

    public Task InitializeAsync() => StartAsync();

    private async Task StartAsync(Action<TacticalRmmSettings>? configure = null) {
        Directory.CreateDirectory(_tempDir);
        SetEnv("MCP_ALLOW_OPEN_DCR", "1");
        SetEnv("MCP_DCR_INITIAL_ACCESS_TOKEN", null);
        SetEnv("MCP_DCR_ALLOWED_REDIRECT_URIS", RedirectUri);
        SetEnv("MCP_HTTP_STATELESS", null);
        SetEnv("MCP_TOOLSETS", null);
        SetEnv("TRMM_TOKEN_STORE_BACKEND", null);
        SetEnv("TRMM_DPKEY_DIR", Path.Combine(_tempDir, "dp-keys"));
        SetEnv("TRMM_WEBHOOK_SECRET", null);
        SetEnv("TRMM_API_CATALOG", "off");

        var trmm = new StubHttpHandler { Responder = RespondAsTacticalRmm };
        var settings = new TacticalRmmSettings {
            Url = TrmmUrl,
            TokenStorePath = Path.Combine(_tempDir, "tokens.json"),
            SsoBaseUrl = SsoBase,
            SsoCookieDomain = "example.com"
        };
        configure?.Invoke(settings);
        var config = new AppConfig {
            AuthBaseUrl = "http://localhost",
            PublicBaseUrl = "http://localhost",
            HttpPort = 3000,
            TacticalRmm = settings
        };
        _app = HttpHost.Build([], config, DateTime.UtcNow, "text", builder => {
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton<IHttpClientFactory>(new SingleHttpClientFactory(new HttpClient(trmm)));
            builder.Services.AddSingleton<TimeProvider>(_clock);
        });
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    private async Task RestartAsync(Action<TacticalRmmSettings> configure) {
        _client.Dispose();
        await _app!.DisposeAsync();
        await StartAsync(configure);
    }

    public async Task DisposeAsync() {
        _client?.Dispose();
        if (_app is not null) {
            await _app.DisposeAsync();
        }
        foreach (var (name, value) in _priorEnv) {
            Environment.SetEnvironmentVariable(name, value);
        }
        TokenStoreRuntime.DisableDefaultFallback = _priorFallback;
        try {
            Directory.Delete(_tempDir, recursive: true);
        } catch (IOException) {
        }
    }

    private void SetEnv(string name, string? value) {
        _priorEnv.TryAdd(name, Environment.GetEnvironmentVariable(name));
        Environment.SetEnvironmentVariable(name, value);
    }

    private static string? Cookie(HttpRequestMessage request, string name) =>
        request.Headers.TryGetValues("Cookie", out var values)
            ? values.SelectMany(v => v.Split(';')).Select(p => p.Trim().Split('=', 2))
                .Where(p => p.Length == 2 && p[0] == name).Select(p => p[1]).FirstOrDefault()
            : null;

    private static string? Header(HttpRequestMessage request, string name) =>
        request.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

    private HttpResponseMessage RespondAsTacticalRmm(HttpRequestMessage request) {
        if (_unreachable is { } failure) {
            throw failure;
        }
        var body = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
        _trmmRequests.Add((request, body));
        var path = request.RequestUri!.AbsolutePath;
        if (_badGateway) {
            return new HttpResponseMessage(HttpStatusCode.BadGateway);
        }
        switch (path) {
            case "/_allauth/browser/v1/config/": {
                var response = Json("""{"status":200,"data":{"socialaccount":{"providers":[{"id":"Entra","name":"Entra ID","icon":"mdi-microsoft"}]}}}""");
                response.Headers.Add("Set-Cookie", $"csrftoken={Csrf}; Domain=example.com; Path=/; SameSite=Lax");
                return response;
            }
            case "/_allauth/browser/v1/auth/provider/redirect/": {
                var form = QueryHelpers.ParseQuery(body);
                if (Cookie(request, "csrftoken") != Csrf || form["csrfmiddlewaretoken"] != Csrf || Header(request, "Origin") != TrmmUrl) {
                    return new HttpResponseMessage(HttpStatusCode.Forbidden);
                }
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                if (_redirectError is { } error) {
                    redirect.Headers.Location = new Uri($"https://rmm.example.com/account/provider/callback?error={error}&error_process=login");
                    return redirect;
                }
                redirect.Headers.Location = new Uri(IdpUrl);
                redirect.Headers.Add("Set-Cookie", $"sessionid={PreLoginSession}; Domain=example.com; HttpOnly; Path=/; SameSite=Lax; Secure");
                return redirect;
            }
            case "/accounts/ssoproviders/token/":
                if (Cookie(request, "sessionid") != SignedInSession || Cookie(request, "csrftoken") != Csrf || Header(request, "X-CSRFToken") != Csrf) {
                    return new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("\"No pending login session found\"") };
                }
                return Knox("alice", ",\"provider\":\"Entra\",\"name\":\"Alice A\"");
            case "/v2/checkcreds/":
                if (_throttle) {
                    return new HttpResponseMessage((HttpStatusCode)429);
                }
                if (!body!.Contains("\"password\":\"right\"", StringComparison.Ordinal)) {
                    return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("\"Bad credentials\"") };
                }
                return _totpSetUp ? Json("""{"totp":true}""") : Json("""{"expiry":null,"token":"setup-token","totp":false}""");
            case "/v2/login/":
                return body!.Contains("\"twofactor\":\"123456\"", StringComparison.Ordinal)
                    ? Knox("bob", "")
                    : new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("\"Bad credentials\"") };
            case "/logout/":
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            case "/clients/":
                return Json("""[{"id":1,"name":"Acme","sites":[]}]""");
            default:
                return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private HttpResponseMessage Knox(string username, string extra) {
        var n = Interlocked.Increment(ref _knoxIssued);
        var expiry = _clock.GetUtcNow().AddHours(5).ToString("O");
        return Json($$"""{"expiry":"{{expiry}}","token":"knox_{{n}}","username":"{{username}}"{{extra}}}""");
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static (string Verifier, string Challenge) Pkce() {
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        return (verifier, Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))));
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private async Task<string> RegisterClientAsync() {
        using var response = await _client.PostAsJsonAsync("/register",
            new { redirect_uris = new[] { RedirectUri }, client_name = "oauth-flow-test" });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("client_id").GetString()!;
    }

    private async Task<string> AuthorizeAsync(string clientId, string challenge) {
        using var authorize = await _client.GetAsync(
            $"/authorize?client_id={clientId}&redirect_uri={Uri.EscapeDataString(RedirectUri)}" +
            $"&code_challenge={challenge}&code_challenge_method=S256&state=client-state");
        Assert.Equal(HttpStatusCode.Redirect, authorize.StatusCode);
        var signIn = authorize.Headers.Location!;
        Assert.Equal("/signin", signIn.AbsolutePath);
        return QueryHelpers.ParseQuery(signIn.Query)["state"].ToString();
    }

    private async Task<string> SignInPageAsync(string state) {
        using var page = await _client.GetAsync($"/signin?state={state}");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        return await page.Content.ReadAsStringAsync();
    }

    private async Task<HttpResponseMessage> SsoCallbackAsync(string state, string? session, string? error = null) {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"/sso/callback?state={state}" + (error is null ? "" : $"&error={error}&error_process=login"));
        if (session is not null) {
            request.Headers.Add("Cookie", $"sessionid={session}; csrftoken={Csrf}");
        }
        return await _client.SendAsync(request);
    }

    private static string CodeFrom(HttpResponseMessage response) {
        Assert.True(response.StatusCode == HttpStatusCode.Redirect, response.Content.ReadAsStringAsync().GetAwaiter().GetResult());
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var back = response.Headers.Location!;
        Assert.StartsWith(RedirectUri, back.ToString(), StringComparison.Ordinal);
        var query = QueryHelpers.ParseQuery(back.Query);
        Assert.Equal("client-state", query["state"].ToString());
        return query["code"].ToString();
    }

    private Task<HttpResponseMessage> ExchangeCodeAsync(string clientId, string code, string verifier) =>
        _client.PostAsync("/token", new FormUrlEncodedContent(new Dictionary<string, string> {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["code_verifier"] = verifier,
            ["client_id"] = clientId,
            ["redirect_uri"] = RedirectUri
        }));

    private async Task<HttpResponseMessage> ConsentAsync(HttpResponseMessage callback, string state, string decision, bool withCookie = true) {
        var page = await callback.Content.ReadAsStringAsync();
        var nonce = Regex.Match(page, "name=\"nonce\" value=\"([^\"]+)\"").Groups[1].Value;
        var cookie = callback.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(SignInEndpoints.ConsentCookieName + "=", StringComparison.Ordinal));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/sso/continue") {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["state"] = state, ["nonce"] = nonce, ["decision"] = decision })
        };
        if (withCookie) {
            request.Headers.Add("Cookie", cookie.Split(';')[0]);
        }
        return await _client.SendAsync(request);
    }

    [Fact]
    public async Task A_link_straight_to_sso_start_still_asks_the_user_before_issuing_a_code() {
        var state = await AuthorizeAsync(await RegisterClientAsync(), Pkce().Challenge);
        using (await _client.GetAsync($"/sso/start?state={state}&provider=Entra")) { }

        using var callback = await SsoCallbackAsync(state, SignedInSession);

        Assert.Equal(HttpStatusCode.OK, callback.StatusCode);
        var page = await callback.Content.ReadAsStringAsync();
        Assert.Contains("Allowing lets", page, StringComparison.Ordinal);
        Assert.Contains("client.example", page, StringComparison.Ordinal);
        Assert.Null(callback.Headers.Location);
    }

    [Fact]
    public async Task Consent_needs_the_cookie_from_the_browser_that_signed_in_and_cancel_logs_out() {
        var state = await AuthorizeAsync(await RegisterClientAsync(), Pkce().Challenge);
        using (await _client.GetAsync($"/sso/start?state={state}&provider=Entra")) { }
        using var callback = await SsoCallbackAsync(state, SignedInSession);

        using var forged = await ConsentAsync(callback, state, "allow", withCookie: false);

        Assert.Contains("come from the browser that signed in", await forged.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Null(forged.Headers.Location);
        Assert.Contains(_trmmRequests, r => r.Request.RequestUri!.AbsolutePath == "/logout/");

        var state2 = await AuthorizeAsync(await RegisterClientAsync(), Pkce().Challenge);
        using (await _client.GetAsync($"/sso/start?state={state2}&provider=Entra")) { }
        using var callback2 = await SsoCallbackAsync(state2, SignedInSession);
        using var cancelled = await ConsentAsync(callback2, state2, "cancel");

        Assert.Contains("Sign-in cancelled", await cancelled.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    private string _signedInClientId = "";

    private async Task<HttpResponseMessage> RefreshAsync(string refresh, string? clientId) {
        var form = new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["refresh_token"] = refresh };
        if (clientId is not null) {
            form["client_id"] = clientId;
        }
        return await _client.PostAsync("/token", new FormUrlEncodedContent(form));
    }

    private async Task<JsonElement> SsoSignInAsync() {
        var clientId = await RegisterClientAsync();
        _signedInClientId = clientId;
        var (verifier, challenge) = Pkce();
        var state = await AuthorizeAsync(clientId, challenge);
        using var start = await _client.GetAsync($"/sso/start?state={state}&provider=Entra");
        Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        using var callback = await SsoCallbackAsync(state, SignedInSession);
        using var allowed = await ConsentAsync(callback, state, "allow");
        using var token = await ExchangeCodeAsync(clientId, CodeFrom(allowed), verifier);
        Assert.Equal(HttpStatusCode.OK, token.StatusCode);
        return await token.Content.ReadFromJsonAsync<JsonElement>();
    }

    private async Task<HttpResponseMessage> CallToolAsync(string? bearer, string tool, object? arguments = null) {
        var parameters = new Dictionary<string, object> {
            ["_meta"] = new Dictionary<string, object> {
                ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28",
                ["io.modelcontextprotocol/clientCapabilities"] = new { },
                ["io.modelcontextprotocol/clientInfo"] = new { name = "t", version = "0" }
            },
            ["name"] = tool,
            ["arguments"] = arguments ?? new { }
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") {
            Content = new StringContent(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = parameters }),
                Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Headers.Add("MCP-Protocol-Version", "2026-07-28");
        request.Headers.Add("Mcp-Method", "tools/call");
        request.Headers.Add("Mcp-Name", tool);
        if (bearer is not null) {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }
        return await _client.SendAsync(request);
    }

    private static async Task<string> ToolTextAsync(HttpResponseMessage response) {
        var body = await response.Content.ReadAsStringAsync();
        var data = body.Split('\n').Select(l => l.Trim())
            .LastOrDefault(l => l.StartsWith("data:", StringComparison.Ordinal))?["data:".Length..] ?? body;
        return JsonElement.Parse(data).GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
    }

    [GeneratedRegex("href=\"([^\"]*/sso/start[^\"]*)\"")]
    private static partial Regex SsoLink();

    [Fact]
    public async Task Sso_sign_in_runs_through_TacticalRmm_and_ends_with_a_bearer_holding_the_knox_token() {
        var clientId = await RegisterClientAsync();
        var (verifier, challenge) = Pkce();
        var state = await AuthorizeAsync(clientId, challenge);

        var page = await SignInPageAsync(state);
        var link = WebUtility.HtmlDecode(SsoLink().Match(page).Groups[1].Value);
        Assert.StartsWith(SsoBase + "/start?state=" + state, link, StringComparison.Ordinal);
        Assert.Contains("Sign in with Entra ID", page, StringComparison.Ordinal);
        Assert.Contains("name=\"totp\"", page, StringComparison.Ordinal);

        using var start = await _client.GetAsync(new Uri(link).PathAndQuery);
        Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        Assert.Equal(IdpUrl, start.Headers.Location!.ToString());
        var setCookie = Assert.Single(start.Headers.GetValues("Set-Cookie"));
        Assert.StartsWith($"sessionid={PreLoginSession};", setCookie, StringComparison.Ordinal);
        Assert.Contains("domain=example.com", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);
        var redirectCall = Assert.Single(_trmmRequests, r => r.Request.RequestUri!.AbsolutePath == "/_allauth/browser/v1/auth/provider/redirect/");
        var form = QueryHelpers.ParseQuery(redirectCall.Body);
        Assert.Equal("Entra", form["provider"].ToString());
        Assert.Equal("login", form["process"].ToString());
        Assert.Equal($"{SsoBase}/callback?state={state}", form["callback_url"].ToString());

        using var callback = await SsoCallbackAsync(state, SignedInSession);
        Assert.Contains(callback.Headers.GetValues("Set-Cookie"), c => c.StartsWith("sessionid=;", StringComparison.Ordinal));
        Assert.Contains("Allowing lets", await callback.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        using var allowed = await ConsentAsync(callback, state, "allow");
        var code = CodeFrom(allowed);

        using var tokenResponse = await ExchangeCodeAsync(clientId, code, verifier);
        Assert.Equal(HttpStatusCode.OK, tokenResponse.StatusCode);
        var bearer = (await tokenResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("access_token").GetString()!;
        Assert.StartsWith("mcp_", bearer, StringComparison.Ordinal);

        var session = await _app!.Services.GetRequiredService<ITokenStore>().GetTokenAsync(bearer);
        Assert.Equal("knox:knox_1", session!.AccessToken);
        Assert.Equal("alice (Entra)", session.Principal);

        using var tool = await CallToolAsync(bearer, "trmm_list_clients");
        Assert.Contains("Acme", await ToolTextAsync(tool), StringComparison.Ordinal);
        var clients = Assert.Single(_trmmRequests, r => r.Request.RequestUri!.AbsolutePath == "/clients/");
        Assert.Equal("Token", clients.Request.Headers.Authorization!.Scheme);
        Assert.Equal("knox_1", clients.Request.Headers.Authorization.Parameter);
    }

    [Fact]
    public async Task A_bearer_without_sign_in_is_refused() {
        using var response = await CallToolAsync(null, "trmm_list_clients");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task A_refused_callback_url_explains_the_allowed_hosts_setting() {
        _redirectError = "invalid_url";
        var state = await AuthorizeAsync(await RegisterClientAsync(), Pkce().Challenge);

        using var start = await _client.GetAsync($"/sso/start?state={state}&provider=Entra");

        Assert.Equal(HttpStatusCode.BadRequest, start.StatusCode);
        Assert.False(start.Headers.Contains("Set-Cookie"));
        Assert.Contains("ALLOWED_HOSTS", await start.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Contains("Try again", await start.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unknown_provider_is_refused_before_contacting_the_identity_provider() {
        var state = await AuthorizeAsync(await RegisterClientAsync(), Pkce().Challenge);

        using var start = await _client.GetAsync($"/sso/start?state={state}&provider=Okta");

        Assert.Equal(HttpStatusCode.BadRequest, start.StatusCode);
        Assert.DoesNotContain(_trmmRequests, r => r.Request.RequestUri!.AbsolutePath.Contains("redirect", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_callback_without_the_session_cookie_explains_the_cookie_domain() {
        var state = await AuthorizeAsync(await RegisterClientAsync(), Pkce().Challenge);
        using (var start = await _client.GetAsync($"/sso/start?state={state}&provider=Entra")) {
            Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        }

        using var callback = await SsoCallbackAsync(state, session: null);

        Assert.Equal(HttpStatusCode.BadRequest, callback.StatusCode);
        var text = await callback.Content.ReadAsStringAsync();
        Assert.Contains("example.com", text, StringComparison.Ordinal);
        Assert.Contains("TRMM_SSO_BASE_URL", text, StringComparison.Ordinal);
        Assert.DoesNotContain(_trmmRequests, r => r.Request.RequestUri!.AbsolutePath == "/accounts/ssoproviders/token/");
    }

    [Fact]
    public async Task A_session_tactical_rmm_did_not_sign_in_is_refused() {
        var state = await AuthorizeAsync(await RegisterClientAsync(), Pkce().Challenge);
        using (var start = await _client.GetAsync($"/sso/start?state={state}&provider=Entra")) {
            Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        }

        using var callback = await SsoCallbackAsync(state, PreLoginSession);

        Assert.Equal(HttpStatusCode.BadRequest, callback.StatusCode);
        Assert.Contains("no signed-in SSO session", await callback.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_allauth_error_on_the_callback_is_shown_and_ends_the_sign_in() {
        var state = await AuthorizeAsync(await RegisterClientAsync(), Pkce().Challenge);

        using var callback = await SsoCallbackAsync(state, SignedInSession, error: "signup_closed");
        using var again = await SsoCallbackAsync(state, SignedInSession);

        Assert.Equal(HttpStatusCode.BadRequest, callback.StatusCode);
        Assert.Contains("refused to create a user", await callback.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Contains("expired", await again.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unknown_state_shows_the_expired_page() {
        using var page = await _client.GetAsync("/signin?state=nope");
        using var start = await _client.GetAsync("/sso/start?state=nope&provider=Entra");

        Assert.Equal(HttpStatusCode.BadRequest, page.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, start.StatusCode);
        Assert.Empty(_trmmRequests);
    }

    [Fact]
    public async Task Sso_is_hidden_when_the_sso_routes_are_not_under_the_cookie_domain() {
        await RestartAsync(s => s.SsoBaseUrl = "https://mcp.other.example/sso");
        var state = await AuthorizeAsync(await RegisterClientAsync(), Pkce().Challenge);

        var page = await SignInPageAsync(state);
        using var start = await _client.GetAsync($"/sso/start?state={state}&provider=Entra");

        Assert.DoesNotContain("/sso/start", page, StringComparison.Ordinal);
        Assert.Contains("name=\"password\"", page, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, start.StatusCode);
    }

    [Fact]
    public async Task With_only_sso_the_sign_in_page_still_names_who_gets_access_before_starting_it() {
        await RestartAsync(s => s.AuthMethods = [TacticalRmmAuthMethods.Sso]);
        var state = await AuthorizeAsync(await RegisterClientAsync(), Pkce().Challenge);

        using var response = await _client.GetAsync($"/signin?state={state}");
        var page = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains($"{SsoBase}/start?state={state}&amp;provider=Entra", page, StringComparison.Ordinal);
        Assert.Contains("Signing in lets <code>client.example</code> act as you", page, StringComparison.Ordinal);
        Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
        Assert.Contains("frame-ancestors 'none'", response.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
    }

    [Fact]
    public async Task Pages_load_their_stylesheets_from_the_auth_base_url() {
        using var expired = await _client.GetAsync("/sso/callback?state=nope");
        var page = await expired.Content.ReadAsStringAsync();
        var hrefs = Regex.Matches(page, "rel=\"stylesheet\" href=\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToList();

        Assert.Equal(2, hrefs.Count);
        Assert.DoesNotContain("<style", page, StringComparison.Ordinal);
        foreach (var href in hrefs) {
            Assert.StartsWith("http://localhost/signin/assets/", href, StringComparison.Ordinal);
            using var css = await _client.GetAsync(href);
            Assert.Equal(HttpStatusCode.OK, css.StatusCode);
            Assert.Equal("text/css", css.Content.Headers.ContentType!.MediaType);
            Assert.True(css.Headers.CacheControl!.Public);
        }
    }

    [Fact]
    public async Task Fonts_named_in_the_stylesheet_load_from_another_origin() {
        var css = await _client.GetStringAsync("/signin/assets/signin.css");
        var fonts = Regex.Matches(css, "url\\(\"([^\"]+)\"\\)").Select(m => m.Groups[1].Value).ToList();

        Assert.Equal(3, fonts.Count);
        foreach (var font in fonts) {
            using var response = await _client.GetAsync("/signin/assets/" + font);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("font/woff2", response.Content.Headers.ContentType!.MediaType);
            Assert.Equal("*", response.Headers.GetValues("Access-Control-Allow-Origin").Single());
        }
        using var missing = await _client.GetAsync("/signin/assets/nope.css");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task An_sso_callback_carrying_two_session_cookies_is_refused() {
        var state = await AuthorizeAsync(await RegisterClientAsync(), Pkce().Challenge);
        await SignInPageAsync(state);
        using (await _client.GetAsync($"/sso/start?state={state}&provider=Entra")) { }

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/sso/callback?state={state}");
        request.Headers.Add("Cookie", $"sessionid=attacker-session; sessionid={SignedInSession}; csrftoken={Csrf}");
        using var callback = await _client.SendAsync(request);

        Assert.Contains("More than one Tactical RMM session cookie", await callback.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.DoesNotContain(_trmmRequests, r => r.Request.RequestUri!.AbsolutePath == "/accounts/ssoproviders/token/");
    }

    [Fact]
    public async Task One_sign_in_link_allows_five_password_attempts() {
        var state = await AuthorizeAsync(await RegisterClientAsync(), Pkce().Challenge);

        for (var i = 1; i < SignInEndpoints.MaxLocalAttempts; i++) {
            using var bad = await LocalAsync(state, "wrong", "123456", username: "user" + i);
            Assert.Contains("rejected the username or password", await bad.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        using var last = await LocalAsync(state, "wrong", "123456", username: "user-last");
        using var after = await LocalAsync(state, "right", "123456");

        Assert.Contains("Too many failed attempts for this sign-in", await last.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Contains("expired", await after.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_username_with_five_recent_failures_is_refused_before_reaching_TacticalRmm() {
        for (var i = 0; i < LocalSignInThrottle.MaxFailures; i++) {
            var state = await AuthorizeAsync(await RegisterClientAsync(), Pkce().Challenge);
            using var _ = await LocalAsync(state, "wrong", "123456");
        }
        var checks = _trmmRequests.Count(r => r.Request.RequestUri!.AbsolutePath == "/v2/checkcreds/");
        var fresh = await AuthorizeAsync(await RegisterClientAsync(), Pkce().Challenge);

        using var locked = await LocalAsync(fresh, "right", "123456");

        Assert.Contains("Too many failed sign-ins for this username", await locked.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(checks, _trmmRequests.Count(r => r.Request.RequestUri!.AbsolutePath == "/v2/checkcreds/"));
    }

    private async Task<HttpResponseMessage> LocalAsync(string state, string password, string totp, string username = "bob") =>
        await _client.PostAsync("/signin/local", new FormUrlEncodedContent(new Dictionary<string, string> {
            ["state"] = state, ["username"] = username, ["password"] = password, ["totp"] = totp
        }));

    [Fact]
    public async Task Local_sign_in_checks_credentials_then_totp_and_issues_a_knox_backed_session() {
        var clientId = await RegisterClientAsync();
        var (verifier, challenge) = Pkce();
        var state = await AuthorizeAsync(clientId, challenge);

        using var badTotp = await LocalAsync(state, "right", "000000");
        Assert.Equal(HttpStatusCode.OK, badTotp.StatusCode);
        var retryPage = await badTotp.Content.ReadAsStringAsync();
        Assert.Contains("two-factor code", retryPage, StringComparison.Ordinal);
        Assert.Matches("action=\"https?://[^\"/]+(:\\d+)?/signin/local\"", retryPage);

        using var ok = await LocalAsync(state, "right", "123456");
        using var token = await ExchangeCodeAsync(clientId, CodeFrom(ok), verifier);
        var bearer = (await token.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("access_token").GetString()!;
        var session = await _app!.Services.GetRequiredService<ITokenStore>().GetTokenAsync(bearer);
        Assert.Equal("knox:knox_1", session!.AccessToken);
        Assert.Equal("bob", session.Principal);
    }

    [Fact]
    public async Task Local_sign_in_refuses_bad_passwords_missing_totp_setup_and_throttling() {
        var state = await AuthorizeAsync(await RegisterClientAsync(), Pkce().Challenge);

        using var bad = await LocalAsync(state, "wrong", "123456");
        Assert.Contains("rejected the username or password", await bad.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        _totpSetUp = false;
        using var noTotp = await LocalAsync(state, "right", "123456");
        Assert.Contains("no two-factor (TOTP) set up", await noTotp.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        var logout = Assert.Single(_trmmRequests, r => r.Request.RequestUri!.AbsolutePath == "/logout/");
        Assert.Equal("setup-token", logout.Request.Headers.Authorization!.Parameter);

        _throttle = true;
        using var throttled = await LocalAsync(state, "right", "123456");
        Assert.Contains("throttling", await throttled.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(0, _knoxIssued);
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("refused")]
    public async Task Local_sign_in_says_when_TacticalRmm_does_not_answer_and_does_not_count_it_as_a_failure(string failure) {
        var state = await AuthorizeAsync(await RegisterClientAsync(), Pkce().Challenge);
        _unreachable = failure == "timeout"
            ? new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.", new TimeoutException())
            : new HttpRequestException("Connection refused");

        for (var i = 0; i <= LocalSignInThrottle.MaxFailures; i++) {
            using var page = await LocalAsync(state, "right", "123456");
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            Assert.Contains("didn't answer", WebUtility.HtmlDecode(await page.Content.ReadAsStringAsync()), StringComparison.Ordinal);
        }

        _unreachable = null;
        using var ok = await LocalAsync(state, "right", "123456");
        Assert.Equal(HttpStatusCode.Redirect, ok.StatusCode);
        Assert.Equal(1, _knoxIssued);
    }

    [Fact]
    public async Task Refresh_keeps_working_while_the_knox_token_lives_and_stops_when_it_lapses() {
        var tokens = await SsoSignInAsync();
        var refresh = tokens.GetProperty("refresh_token").GetString()!;

        using var refreshed = await RefreshAsync(refresh, _signedInClientId);
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        var next = (await refreshed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("refresh_token").GetString()!;

        _clock.Advance(TimeSpan.FromHours(6));
        using var lapsed = await RefreshAsync(next, _signedInClientId);
        Assert.Equal(HttpStatusCode.BadRequest, lapsed.StatusCode);
        Assert.Equal("invalid_grant", (await lapsed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
    }

    [Theory]
    [InlineData("other-client")]
    [InlineData(null)]
    public async Task A_refresh_token_presented_by_another_client_or_none_revokes_the_session(string? presentedBy) {
        var tokens = await SsoSignInAsync();
        var bearer = tokens.GetProperty("access_token").GetString()!;

        using var stolen = await RefreshAsync(tokens.GetProperty("refresh_token").GetString()!, presentedBy);

        Assert.Equal(HttpStatusCode.BadRequest, stolen.StatusCode);
        Assert.Equal("invalid_grant", (await stolen.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        Assert.Null(await _app!.Services.GetRequiredService<ITokenStore>().GetTokenAsync(bearer));
    }

    [Fact]
    public async Task Sign_out_revokes_the_knox_token_and_the_session() {
        var bearer = (await SsoSignInAsync()).GetProperty("access_token").GetString()!;

        using var signOut = await CallToolAsync(bearer, "trmm_sign_out");
        Assert.Contains("Signed out", await ToolTextAsync(signOut), StringComparison.Ordinal);
        var logout = Assert.Single(_trmmRequests, r => r.Request.RequestUri!.AbsolutePath == "/logout/");
        Assert.Equal("knox_1", logout.Request.Headers.Authorization!.Parameter);

        using var after = await CallToolAsync(bearer, "trmm_list_clients");
        Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
    }

    [Fact]
    public async Task Code_exchange_rejects_a_wrong_verifier() {
        var clientId = await RegisterClientAsync();
        var (_, challenge) = Pkce();
        var state = await AuthorizeAsync(clientId, challenge);
        using var callback = await LocalAsync(state, "right", "123456");

        using var wrong = await ExchangeCodeAsync(clientId, CodeFrom(callback), Pkce().Verifier);

        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
    }

    [Fact]
    public async Task Authorize_rejects_an_unregistered_redirect_uri() {
        var clientId = await RegisterClientAsync();

        using var response = await _client.GetAsync(
            $"/authorize?client_id={clientId}&redirect_uri={Uri.EscapeDataString("https://attacker.example/cb")}" +
            $"&code_challenge={Pkce().Challenge}&code_challenge_method=S256");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Login_in_http_mode_says_to_reconnect_and_starts_no_flow() {
        using var response = await _client.GetAsync("/login");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("reconnect the Tactical RMM connector", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Empty(_trmmRequests);
    }

    [Fact]
    public async Task Registration_limits_the_number_and_size_of_redirect_uris_and_the_body() {
        Task<HttpResponseMessage> Register(IEnumerable<string> uris) => _client.PostAsJsonAsync("/register", new { redirect_uris = uris });

        using var many = await Register(Enumerable.Repeat(RedirectUri, 11));
        using var longUri = await Register(["https://claude.ai/" + new string('a', 2048)]);
        using var huge = await _client.PostAsync("/register", new StringContent(
            JsonSerializer.Serialize(new { redirect_uris = Enumerable.Repeat(RedirectUri, 5000) }), Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, many.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, longUri.StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, huge.StatusCode);
    }

    [Fact]
    public async Task Consent_cookie_reaches_the_continue_route_when_sso_is_served_from_another_path() {
        await RestartAsync(s => s.SsoBaseUrl = "https://api.example.com/mcp-sso");
        var state = await AuthorizeAsync(await RegisterClientAsync(), Pkce().Challenge);
        using (await _client.GetAsync($"/sso/start?state={state}&provider=Entra")) {
        }

        using var callback = await SsoCallbackAsync(state, SignedInSession);

        var cookie = callback.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(SignInEndpoints.ConsentCookieName + "=", StringComparison.Ordinal));
        var jar = new CookieContainer();
        jar.SetCookies(new Uri("https://api.example.com/mcp-sso/callback"), cookie);
        Assert.Contains(SignInEndpoints.ConsentCookieName, jar.GetCookieHeader(new Uri("https://api.example.com/mcp-sso/continue")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Exchanging_a_code_marks_the_client_as_used() {
        var clientId = await RegisterClientAsync();
        var (verifier, challenge) = Pkce();
        var state = await AuthorizeAsync(clientId, challenge);
        using var signIn = await _client.PostAsync("/signin/local", new FormUrlEncodedContent(new Dictionary<string, string> {
            ["state"] = state, ["username"] = "bob", ["password"] = "right", ["totp"] = "123456"
        }));
        var clients = _app!.Services.GetRequiredService<ClientRegistrationStore>();
        Assert.False(clients.Get(clientId)!.HasSignedIn);

        using var token = await ExchangeCodeAsync(clientId, CodeFrom(signIn), verifier);

        Assert.Equal(HttpStatusCode.OK, token.StatusCode);
        Assert.True(clients.Get(clientId)!.HasSignedIn);
    }

    [Fact]
    public async Task A_TacticalRmm_server_error_does_not_count_as_a_wrong_password() {
        var state = await AuthorizeAsync(await RegisterClientAsync(), Pkce().Challenge);
        _badGateway = true;
        for (var i = 0; i <= LocalSignInThrottle.MaxFailures; i++) {
            using var page = await LocalAsync(state, "right", "123456");
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        }

        _badGateway = false;
        using var ok = await LocalAsync(state, "right", "123456");

        Assert.Equal(HttpStatusCode.Redirect, ok.StatusCode);
    }
}
