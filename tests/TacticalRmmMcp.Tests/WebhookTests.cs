using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using TacticalRmmMcp.Modules.Authentication.Services;
using TacticalRmmMcp.Modules.Common.Models;
using TacticalRmmMcp.Modules.Hosting;
using TacticalRmmMcp.Modules.Mcp;
using TacticalRmmMcp.Modules.TacticalRmm.Caching;
using TacticalRmmMcp.Modules.TacticalRmm.Endpoints;
using TacticalRmmMcp.Tests.TestDoubles;
using Xunit;

namespace TacticalRmmMcp.Tests;

[Collection("ProcessState")]
public sealed class WebhookTests : IAsyncLifetime {
    private const string AgentId = "AbCdEfGhIjKlMnOpQrStUvWxYz";
    private const string TrmmUrl = "https://api.example.com";
    private const string WebhookSecret = "webhook-test-secret-0123456789abcdef";

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "tacticalrmm-mcp-webhook-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, string?> _priorEnv = [];
    private readonly bool _priorFallback = TokenStoreRuntime.DisableDefaultFallback;
    private readonly McpHostMode _priorMode = McpRuntime.HostMode;
    private readonly ManualTimeProvider _clock = new();
    private readonly RecordingNotifier _notifier = new();
    private WebApplication? _app;
    private HttpClient _client = null!;

    private static readonly string[] HttpRoutes = [
        "/.well-known/mcp/schema",
        "/.well-known/oauth-authorization-server",
        "/.well-known/oauth-authorization-server/{*resourcePath}",
        "/.well-known/oauth-protected-resource",
        "/.well-known/oauth-protected-resource/{*resourcePath}",
        "/authorize",
        "/health",
        "/login",
        "/mcp/",
        "/ready",
        "/register",
        "/signin",
        "/signin/assets/{file}",
        "/signin/local",
        "/sso/callback",
        "/sso/continue",
        "/sso/start",
        "/token",
        "/webhooks/tacticalrmm"
    ];

    private async Task StartAsync(params (string Name, string? Value)[] env) {
        Directory.CreateDirectory(_tempDir);
        SetEnv("TRMM_API_CATALOG", "off");
        SetEnv("TRMM_TOKEN_STORE_BACKEND", null);
        SetEnv("TRMM_CACHE", null);
        SetEnv("TRMM_CACHE_TIERS", null);
        SetEnv("TRMM_DPKEY_DIR", Path.Combine(_tempDir, "dp-keys"));
        SetEnv("MCP_HTTP_STATELESS", null);
        SetEnv("MCP_ALLOW_OPEN_DCR", "1");
        SetEnv("MCP_DCR_INITIAL_ACCESS_TOKEN", null);
        SetEnv("MCP_DCR_ALLOWED_REDIRECT_URIS", "https://client.example/callback");
        SetEnv("TRMM_WEBHOOK_SECRET", WebhookSecret);
        foreach (var name in new[] { "MCP_TOOLSETS", "MCP_ENABLED_TOOLS", "TRMM_READ_ONLY", "TRMM_WEBHOOK_USERNAME" }) {
            SetEnv(name, null);
        }
        foreach (var (name, value) in env) {
            SetEnv(name, value);
        }

        var trmm = new StubHttpHandler { Responder = _ => new HttpResponseMessage(HttpStatusCode.NotFound) };
        _app = HttpHost.Build([], new AppConfig {
            AuthBaseUrl = "http://localhost",
            PublicBaseUrl = "http://localhost",
            HttpPort = 3000,
            TacticalRmm = new TacticalRmmSettings { Url = TrmmUrl, TokenStorePath = Path.Combine(_tempDir, "tokens.json") }
        }, DateTime.UtcNow, "text", builder => {
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton<IHttpClientFactory>(new SingleHttpClientFactory(new HttpClient(trmm)));
            builder.Services.AddSingleton<TimeProvider>(_clock);
            builder.Services.AddSingleton<IMcpResourceNotifier>(_notifier);
        });
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    private void SetEnv(string name, string? value) {
        _priorEnv.TryAdd(name, Environment.GetEnvironmentVariable(name));
        Environment.SetEnvironmentVariable(name, value);
    }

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

    private Task<HttpResponseMessage> PostWebhookAsync(string json, AuthenticationHeaderValue? auth = null) {
        var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/tacticalrmm") {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = auth ?? new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes("tacticalrmm-mcp:" + WebhookSecret)));
        return _client.SendAsync(request);
    }

    private static string Delivery(int alertId = 24211) =>
        $$"""{"event":"alert.failure","alert_id":{{alertId}},"agent_id":"{{AgentId}}"}""";

    [Fact]
    public async Task The_webhook_takes_the_secret_as_a_bearer_and_rejects_anything_else() {
        await StartAsync();

        using var bearer = await PostWebhookAsync(Delivery(), new AuthenticationHeaderValue("Bearer", WebhookSecret));
        using var wrong = await PostWebhookAsync(Delivery(), new AuthenticationHeaderValue("Bearer", "nope"));
        using var wrongUser = await PostWebhookAsync(Delivery(), new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes("someone:" + WebhookSecret))));
        using var token = await PostWebhookAsync(Delivery(), new AuthenticationHeaderValue("Token", WebhookSecret));

        Assert.Equal(HttpStatusCode.NoContent, bearer.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, wrongUser.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, token.StatusCode);
    }

    [Fact]
    public async Task An_alert_delivery_evicts_cached_reads_of_its_agent_and_the_alert_lists() {
        await StartAsync(("TRMM_CACHE_TIERS", "reference,entity,list"));
        var cache = _app!.Services.GetRequiredService<TacticalRmmReadCache>();
        var tenant = TacticalRmmReadCache.TenantKey(_app.Services.GetRequiredService<TacticalRmmSettings>());
        var agentFetches = 0;
        var listFetches = 0;
        var otherFetches = 0;
        Task<int> ReadAgent() => cache.GetOrFetchAsync(tenant, "s", TacticalRmmCacheTier.Entity, "GET /agents/x/", "",
            [TacticalRmmCacheTags.Agent(AgentId)], _ => Task.FromResult(++agentFetches), CancellationToken.None);
        Task<int> ReadAlerts() => cache.GetOrFetchAsync(tenant, "s", TacticalRmmCacheTier.List, "PATCH /alerts/", "",
            [TacticalRmmCacheTags.Alerts], _ => Task.FromResult(++listFetches), CancellationToken.None);
        Task<int> ReadScripts() => cache.GetOrFetchAsync(tenant, "s", TacticalRmmCacheTier.List, "GET /scripts/", "",
            [TacticalRmmCacheTags.Scripts], _ => Task.FromResult(++otherFetches), CancellationToken.None);
        await ReadAgent();
        await ReadAlerts();
        await ReadScripts();

        using var response = await PostWebhookAsync(Delivery());
        await ReadAgent();
        await ReadAlerts();
        await ReadScripts();

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal((2, 2, 1), (agentFetches, listFetches, otherFetches));
    }

    [Fact]
    public async Task A_delivery_notifies_subscribers_of_the_agent_it_names() {
        await StartAsync();

        using var response = await PostWebhookAsync("[" + Delivery(1) + "," + Delivery(2) + "]");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(["trmm://agents/" + AgentId], _notifier.Uris.Distinct());
    }

    [Fact]
    public async Task An_oversized_delivery_is_acknowledged_and_evicts_tenant_wide() {
        await StartAsync();
        var cache = _app!.Services.GetRequiredService<TacticalRmmReadCache>();
        var tenant = TacticalRmmReadCache.TenantKey(_app.Services.GetRequiredService<TacticalRmmSettings>());
        var fetches = 0;
        Task<int> ReadClient() => cache.GetOrFetchAsync(tenant, "session-1", TacticalRmmCacheTier.Entity,
            "GET /clients/99/", "", [TacticalRmmCacheTags.Client(99)], _ => Task.FromResult(++fetches), CancellationToken.None);
        await ReadClient();

        var items = Enumerable.Range(1, TacticalRmmWebhookEndpoint.MaxItemsPerDelivery + 1)
            .Select(i => Delivery(i));
        using var response = await PostWebhookAsync("[" + string.Join(",", items) + "]");
        await ReadClient();

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(2, fetches);
    }

    [Fact]
    public async Task The_server_exposes_only_the_expected_routes() {
        await StartAsync();

        var routes = _app!.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Select(e => "/" + (e.RoutePattern.RawText ?? "").TrimStart('/'))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);

        Assert.Equal(HttpRoutes, routes);
    }

    [Theory]
    [InlineData("""{"event":"alert.failure","alert_id":5}""", "alert:5")]
    [InlineData("""{"event":"alert.resolved","alert_id":"6","agent_id":"abc"}""", "alert:6")]
    [InlineData("""{"event":"alert.failure"}""", "alert")]
    [InlineData("""{"event":"agent.offline","agent_id":"abc"}""", "agent:abc")]
    [InlineData("""{"event":"agent.offline","agent_id":"has space"}""", "unknown")]
    [InlineData("""{"event":"invoice paid","object_id":12}""", "unknown")]
    public void Record_ids_come_from_the_delivery(string json, string record) =>
        Assert.Equal(record, Assert.Single(TacticalRmmWebhookEvents.Parse(Encoding.UTF8.GetBytes(json))).ToString());

    private sealed class RecordingNotifier : IMcpResourceNotifier {
        public List<string> Uris { get; } = [];

        public Task NotifyUpdatedAsync(IEnumerable<string> uris, CancellationToken cancellationToken) {
            Uris.AddRange(uris);
            return Task.CompletedTask;
        }
    }
}
