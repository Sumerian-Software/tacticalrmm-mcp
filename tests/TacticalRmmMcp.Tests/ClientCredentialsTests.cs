using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TacticalRmmMcp.Modules.Authentication.Services;
using TacticalRmmMcp.Modules.Common.Models;
using TacticalRmmMcp.Modules.Hosting;
using TacticalRmmMcp.Modules.Mcp;
using TacticalRmmMcp.Tests.TestDoubles;
using Xunit;

namespace TacticalRmmMcp.Tests;

[Collection("ProcessState")]
public sealed class ClientCredentialsTests : IAsyncLifetime {
    private const string TrmmUrl = "https://api.example.com";
    private readonly string _tempDir = Path.Join(Path.GetTempPath(), "tacticalrmm-mcp-cc-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, string?> _priorEnv = [];
    private readonly McpHostMode _priorMode = McpRuntime.HostMode;
    private readonly bool _priorFallback = TokenStoreRuntime.DisableDefaultFallback;
    private WebApplication? _app;
    private HttpClient _client = null!;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() {
        _client?.Dispose();
        if (_app is not null) {
            await _app.DisposeAsync();
        }
        foreach (var (name, value) in _priorEnv) {
            Environment.SetEnvironmentVariable(name, value);
        }
        TokenStoreRuntime.DisableDefaultFallback = _priorFallback;
        McpRuntime.HostMode = _priorMode;
        if (Directory.Exists(_tempDir)) {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private void SetEnv(string name, string? value) {
        _priorEnv.TryAdd(name, Environment.GetEnvironmentVariable(name));
        Environment.SetEnvironmentVariable(name, value);
    }

    private async Task StartAsync(bool enabled, Func<HttpRequestMessage, HttpResponseMessage>? trmmResponder = null) {
        Directory.CreateDirectory(_tempDir);
        SetEnv("TRMM_API_CATALOG", "off");
        SetEnv("TRMM_TOKEN_STORE_BACKEND", null);
        SetEnv("TRMM_CACHE", null);
        SetEnv("TRMM_DPKEY_DIR", Path.Join(_tempDir, "dp-keys"));
        SetEnv("MCP_HTTP_STATELESS", "1");
        SetEnv("MCP_ALLOW_OPEN_DCR", "1");
        SetEnv("MCP_DCR_INITIAL_ACCESS_TOKEN", null);
        SetEnv("MCP_DCR_ALLOWED_REDIRECT_URIS", "https://client.example/callback");
        SetEnv("TRMM_WEBHOOK_SECRET", null);
        SetEnv(ClientCredentialsOptions.EnabledEnv, enabled ? "true" : null);
        SetEnv(ClientCredentialsOptions.ServiceClientIdEnv, enabled ? "runner-client" : null);
        SetEnv(ClientCredentialsOptions.ServiceClientSecretEnv, enabled ? "super-secret-runner-key" : null);
        SetEnv(ClientCredentialsOptions.ServiceApiKeyEnv, enabled ? "TRMMSERVICEKEY" : null);

        var stub = new StubHttpHandler {
            Responder = trmmResponder ?? DefaultTrmmResponder
        };

        _app = HttpHost.Build([], new AppConfig {
            AuthBaseUrl = "http://localhost",
            PublicBaseUrl = "http://localhost",
            HttpPort = 3000,
            TacticalRmm = new TacticalRmmSettings { Url = TrmmUrl, TokenStorePath = Path.Join(_tempDir, "tokens.json") }
        }, DateTime.UtcNow, "text", builder => {
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton<IHttpClientFactory>(new SingleHttpClientFactory(new HttpClient(stub)));
        });
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    private static HttpResponseMessage DefaultTrmmResponder(HttpRequestMessage req) =>
        req.RequestUri!.AbsolutePath == "/clients/"
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""[{"id":1,"name":"Acme"}]""", Encoding.UTF8, "application/json") }
            : new HttpResponseMessage(HttpStatusCode.NotFound);

    [Fact]
    public void Options_fail_closed_when_enabled_with_missing_fields() {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            [ClientCredentialsOptions.EnabledEnv] = "true"
        }).Build();

        var ex = Assert.Throws<InvalidOperationException>(() => ClientCredentialsOptions.FromConfiguration(config, McpHostMode.Http));
        Assert.Contains(ClientCredentialsOptions.ServiceClientIdEnv, ex.Message, StringComparison.Ordinal);
        Assert.Contains(ClientCredentialsOptions.ServiceClientSecretEnv, ex.Message, StringComparison.Ordinal);
        Assert.Contains(ClientCredentialsOptions.ServiceApiKeyEnv, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Options_read_the_service_api_key_and_hide_secrets_in_ToString() {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            [ClientCredentialsOptions.EnabledEnv] = "true",
            [ClientCredentialsOptions.ServiceClientIdEnv] = "svc-id",
            [ClientCredentialsOptions.ServiceClientSecretEnv] = "svc-secret",
            [ClientCredentialsOptions.ServiceApiKeyEnv] = "svc-api-key"
        }).Build();

        var opts = ClientCredentialsOptions.FromConfiguration(config, McpHostMode.Http);
        Assert.True(opts.Enabled);
        Assert.Equal("svc-api-key", opts.TacticalRmmApiKey);
        Assert.Equal(nameof(ClientCredentialsOptions), opts.ToString());
        Assert.True(opts.VerifyClient("svc-id", "svc-secret"));
        Assert.False(opts.VerifyClient("svc-id", "wrong"));
        Assert.False(opts.VerifyClient("wrong", "svc-secret"));
    }

    [Fact]
    public async Task Discovery_metadata_advertises_client_credentials_only_when_enabled() {
        await StartAsync(enabled: false);
        var disabledJson = await _client.GetStringAsync("/.well-known/oauth-authorization-server");
        using (var doc = JsonDocument.Parse(disabledJson)) {
            var grants = doc.RootElement.GetProperty("grant_types_supported").EnumerateArray().Select(e => e.GetString()).ToList();
            Assert.DoesNotContain("client_credentials", grants);
        }

        await DisposeAsync();
        await StartAsync(enabled: true);
        var enabledJson = await _client.GetStringAsync("/.well-known/oauth-authorization-server");
        using (var doc = JsonDocument.Parse(enabledJson)) {
            var grants = doc.RootElement.GetProperty("grant_types_supported").EnumerateArray().Select(e => e.GetString()).ToList();
            var authMethods = doc.RootElement.GetProperty("token_endpoint_auth_methods_supported").EnumerateArray().Select(e => e.GetString()).ToList();
            Assert.Contains("client_credentials", grants);
            Assert.Contains("client_secret_basic", authMethods);
            Assert.Contains("client_secret_post", authMethods);
        }
    }

    [Fact]
    public async Task Disabled_grant_returns_unsupported_grant_type() {
        await StartAsync(enabled: false);
        using var form = new FormUrlEncodedContent(new Dictionary<string, string> {
            ["grant_type"] = "client_credentials",
            ["client_id"] = "runner-client",
            ["client_secret"] = "super-secret-runner-key"
        });
        using var resp = await _client.PostAsync("/token", form);
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        var body = JsonElement.Parse(await resp.Content.ReadAsStringAsync());
        Assert.Equal("unsupported_grant_type", body.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Basic_auth_issues_mcp_token_without_refresh_token_backed_by_the_service_api_key() {
        HttpRequestMessage? upstream = null;
        await StartAsync(enabled: true, req => {
            upstream = req;
            return DefaultTrmmResponder(req);
        });

        using var tokenReq = new HttpRequestMessage(HttpMethod.Post, "/token") {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> {
                ["grant_type"] = "client_credentials",
                ["resource"] = "http://localhost/mcp"
            })
        };
        var creds = Convert.ToBase64String(Encoding.UTF8.GetBytes("runner-client:super-secret-runner-key"));
        tokenReq.Headers.Authorization = new AuthenticationHeaderValue("Basic", creds);

        using var resp = await _client.SendAsync(tokenReq);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var payload = JsonElement.Parse(await resp.Content.ReadAsStringAsync());
        var accessToken = payload.GetProperty("access_token").GetString();
        Assert.NotNull(accessToken);
        Assert.StartsWith("mcp_", accessToken, StringComparison.Ordinal);
        Assert.Equal("Bearer", payload.GetProperty("token_type").GetString());
        Assert.Equal("http://localhost/mcp", payload.GetProperty("resource").GetString());
        Assert.False(payload.TryGetProperty("refresh_token", out _));
        Assert.Null(upstream);

        var session = await _app!.Services.GetRequiredService<ITokenStore>().GetTokenAsync(accessToken!);
        Assert.Equal("apikey:TRMMSERVICEKEY", session!.AccessToken);
        Assert.Equal("runner-client", session.Principal);

        using var mcpReq = new HttpRequestMessage(HttpMethod.Post, "/mcp") {
            Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""", Encoding.UTF8, "application/json")
        };
        mcpReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        mcpReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        mcpReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        using var mcpResp = await _client.SendAsync(mcpReq);
        Assert.Equal(HttpStatusCode.OK, mcpResp.StatusCode);
    }

    [Fact]
    public async Task Form_post_auth_and_error_cases_enforce_oauth_rules() {
        await StartAsync(enabled: true);

        // Valid client_secret_post
        using (var form = new FormUrlEncodedContent(new Dictionary<string, string> {
            ["grant_type"] = "client_credentials",
            ["client_id"] = "runner-client",
            ["client_secret"] = "super-secret-runner-key"
        }))
        using (var resp = await _client.PostAsync("/token", form)) {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }

        // Wrong secret -> 401 invalid_client
        using (var form = new FormUrlEncodedContent(new Dictionary<string, string> {
            ["grant_type"] = "client_credentials",
            ["client_id"] = "runner-client",
            ["client_secret"] = "wrong-secret"
        }))
        using (var resp = await _client.PostAsync("/token", form)) {
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
            var body = JsonElement.Parse(await resp.Content.ReadAsStringAsync());
            Assert.Equal("invalid_client", body.GetProperty("error").GetString());
        }

        // Invalid resource -> 400 invalid_target
        using (var form = new FormUrlEncodedContent(new Dictionary<string, string> {
            ["grant_type"] = "client_credentials",
            ["client_id"] = "runner-client",
            ["client_secret"] = "super-secret-runner-key",
            ["resource"] = "https://other.example/mcp"
        }))
        using (var resp = await _client.PostAsync("/token", form)) {
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
            var body = JsonElement.Parse(await resp.Content.ReadAsStringAsync());
            Assert.Equal("invalid_target", body.GetProperty("error").GetString());
        }

        // Mixed Basic + form client_secret -> 400 invalid_request
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/token") {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> {
                ["grant_type"] = "client_credentials",
                ["client_id"] = "runner-client",
                ["client_secret"] = "super-secret-runner-key"
            })
        }) {
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes("runner-client:super-secret-runner-key")));
            using var resp = await _client.SendAsync(req);
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
            var body = JsonElement.Parse(await resp.Content.ReadAsStringAsync());
            Assert.Equal("invalid_request", body.GetProperty("error").GetString());
        }
    }

    [Fact]
    public async Task Tool_calls_with_a_client_credentials_token_send_the_api_key_header() {
        HttpRequestMessage? upstream = null;
        await StartAsync(enabled: true, req => {
            upstream = req;
            return DefaultTrmmResponder(req);
        });
        using var form = new FormUrlEncodedContent(new Dictionary<string, string> {
            ["grant_type"] = "client_credentials", ["client_id"] = "runner-client", ["client_secret"] = "super-secret-runner-key"
        });
        using var tokenResp = await _client.PostAsync("/token", form);
        var bearer = JsonElement.Parse(await tokenResp.Content.ReadAsStringAsync()).GetProperty("access_token").GetString();

        using var mcpReq = new HttpRequestMessage(HttpMethod.Post, "/mcp") {
            Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"trmm_list_clients","arguments":{}}}""", Encoding.UTF8, "application/json")
        };
        mcpReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        mcpReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        mcpReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        using var mcpResp = await _client.SendAsync(mcpReq);

        Assert.Equal(HttpStatusCode.OK, mcpResp.StatusCode);
        Assert.Contains("Acme", await mcpResp.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal("TRMMSERVICEKEY", upstream!.Headers.GetValues("X-API-KEY").Single());
        Assert.Null(upstream.Headers.Authorization);
    }
}
