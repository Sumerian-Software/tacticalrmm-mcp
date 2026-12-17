using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using TacticalRmmMcp.Modules.Authentication.Services;
using TacticalRmmMcp.Modules.Common.Models;
using TacticalRmmMcp.Modules.Hosting;
using TacticalRmmMcp.Modules.Mcp;
using TacticalRmmMcp.Modules.TacticalRmm.Caching;
using TacticalRmmMcp.Modules.TacticalRmm.Endpoints;
using TacticalRmmMcp.Modules.TacticalRmm.Events;
using TacticalRmmMcp.Tests.TestDoubles;
using Xunit;

namespace TacticalRmmMcp.Tests;

[Collection("ProcessState")]
public sealed class EventInboxHostTests : IAsyncLifetime {
    private const string TrmmUrl = "https://api.example.com";
    private const string WebhookSecret = "webhook-test-secret-0123456789abcdef";

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "tacticalrmm-mcp-events-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, string?> _priorEnv = [];
    private readonly bool _priorFallback = TokenStoreRuntime.DisableDefaultFallback;
    private readonly McpHostMode _priorMode = McpRuntime.HostMode;
    private readonly ManualTimeProvider _clock = new();
    private WebApplication? _app;
    private HttpClient _client = null!;

    private async Task StartAsync(IEventInbox? inbox = null, params (string Name, string? Value)[] env) {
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

        var trmm = new StubHttpHandler { Responder = r => _trmmResponder(r) };
        _app = HttpHost.Build([], new AppConfig {
            AuthBaseUrl = "http://localhost",
            PublicBaseUrl = "http://localhost",
            HttpPort = 3000,
            TacticalRmm = new TacticalRmmSettings { Url = TrmmUrl, TokenStorePath = Path.Combine(_tempDir, "tokens.json") }
        }, DateTime.UtcNow, "text", builder => {
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton<IHttpClientFactory>(new SingleHttpClientFactory(new HttpClient(trmm)));
            builder.Services.AddSingleton<TimeProvider>(_clock);
            if (inbox is not null) {
                builder.Services.AddSingleton(inbox);
            }
        });
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    private Func<HttpRequestMessage, HttpResponseMessage> _trmmResponder = EventInboxContract.TacticalRmmWithOneAgent;

    private async Task<string> BearerAsync(string? principal = null) =>
        (await _app!.Services.GetRequiredService<ITokenStore>().CreateSessionAsync(
            "knox_access", "refresh", DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds(), principal)).AccessToken;

    [Fact]
    public async Task Events_for_agents_the_user_cannot_see_are_hidden_and_cannot_be_claimed() {
        await StartAsync();
        var bearer = await BearerAsync("alice");
        using var delivered = await PostWebhookAsync(EventInboxContract.Delivery("scoped-1"));
        var id = (await CallAsync(bearer, "trmm_events_list")).GetProperty("events")[0].GetProperty("id").GetString();
        var claimed = await CallAsync(bearer, "trmm_events_claim", new { id });

        _trmmResponder = r => r.RequestUri!.AbsolutePath == "/agents/"
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]", System.Text.Encoding.UTF8, "application/json") }
            : new HttpResponseMessage(HttpStatusCode.NotFound);
        await CallAsync(bearer, "trmm_clear_cache");
        var hidden = await CallAsync(bearer, "trmm_events_list", new { status = "all" });
        var complete = await McpAsync(bearer, "tools/call", "trmm_events_complete", new { id });

        Assert.Equal("user:alice", claimed.GetProperty("event").GetProperty("claimed_by").GetString());
        Assert.Equal(0, hidden.GetProperty("count").GetInt32());
        Assert.True(IsError(complete));
        Assert.Contains("isn't in the inbox", Text(complete), StringComparison.Ordinal);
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

    [Fact]
    public async Task The_webhook_takes_the_secret_as_a_bearer_and_rejects_anything_else() {
        await StartAsync();

        using var bearer = await PostWebhookAsync(EventInboxContract.Delivery("b-1"), new AuthenticationHeaderValue("Bearer", WebhookSecret));
        using var wrong = await PostWebhookAsync(EventInboxContract.Delivery("b-2"), new AuthenticationHeaderValue("Bearer", "nope"));
        using var wrongUser = await PostWebhookAsync(EventInboxContract.Delivery("b-3"), new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes("someone:" + WebhookSecret))));
        using var token = await PostWebhookAsync(EventInboxContract.Delivery("b-4"), new AuthenticationHeaderValue("Token", WebhookSecret));

        Assert.Equal(HttpStatusCode.NoContent, bearer.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, wrongUser.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, token.StatusCode);
        var tenant = TacticalRmmReadCache.TenantKey(_app!.Services.GetRequiredService<TacticalRmmSettings>());
        var stored = Assert.Single(await EventInboxContract.ListAsync(_app.Services.GetRequiredService<IEventInbox>(), EventInboxContract.All, tenant));
        Assert.Equal("b-1", stored.DeliveryId);
    }

    [Fact]
    public async Task An_alert_delivery_evicts_cached_reads_of_its_agent_and_the_alert_lists() {
        await StartAsync(env: [("TRMM_CACHE_TIERS", "reference,entity,list")]);
        var cache = _app!.Services.GetRequiredService<TacticalRmmReadCache>();
        var tenant = TacticalRmmReadCache.TenantKey(_app.Services.GetRequiredService<TacticalRmmSettings>());
        var agentFetches = 0;
        var listFetches = 0;
        var otherFetches = 0;
        Task<int> ReadAgent() => cache.GetOrFetchAsync(tenant, "s", TacticalRmmCacheTier.Entity, "GET /agents/x/", "",
            [TacticalRmmCacheTags.Agent(EventInboxContract.AgentId)], _ => Task.FromResult(++agentFetches), CancellationToken.None);
        Task<int> ReadAlerts() => cache.GetOrFetchAsync(tenant, "s", TacticalRmmCacheTier.List, "PATCH /alerts/", "",
            [TacticalRmmCacheTags.Alerts], _ => Task.FromResult(++listFetches), CancellationToken.None);
        Task<int> ReadScripts() => cache.GetOrFetchAsync(tenant, "s", TacticalRmmCacheTier.List, "GET /scripts/", "",
            [TacticalRmmCacheTags.Scripts], _ => Task.FromResult(++otherFetches), CancellationToken.None);
        await ReadAgent();
        await ReadAlerts();
        await ReadScripts();

        using var response = await PostWebhookAsync(EventInboxContract.Delivery("evict-1"));
        await ReadAgent();
        await ReadAlerts();
        await ReadScripts();

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal((2, 2, 1), (agentFetches, listFetches, otherFetches));
    }

    private async Task<JsonElement> McpAsync(string bearer, string method, string? tool = null, object? arguments = null) {
        var parameters = new Dictionary<string, object> {
            ["_meta"] = new Dictionary<string, object> {
                ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28",
                ["io.modelcontextprotocol/clientCapabilities"] = new { },
                ["io.modelcontextprotocol/clientInfo"] = new { name = "t", version = "0" }
            }
        };
        if (tool is not null) {
            parameters["name"] = tool;
            parameters["arguments"] = arguments ?? new { };
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") {
            Content = new StringContent(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method, @params = parameters }),
                Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Headers.Add("MCP-Protocol-Version", "2026-07-28");
        request.Headers.Add("Mcp-Method", method);
        if (tool is not null) {
            request.Headers.Add("Mcp-Name", tool);
        }
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        var data = body.Split('\n').Select(l => l.Trim())
            .LastOrDefault(l => l.StartsWith("data:", StringComparison.Ordinal))?["data:".Length..] ?? body;
        return JsonElement.Parse(data).GetProperty("result");
    }

    private static string Text(JsonElement result) => result.GetProperty("content")[0].GetProperty("text").GetString()!;

    private static bool IsError(JsonElement result) => result.TryGetProperty("isError", out var e) && e.GetBoolean();

    private async Task<JsonElement> CallAsync(string bearer, string tool, object? arguments = null) {
        var result = await McpAsync(bearer, "tools/call", tool, arguments);
        Assert.False(IsError(result), Text(result));
        return JsonElement.Parse(Text(result));
    }

    private async Task<string[]> ToolNamesAsync(string bearer) =>
        [.. (await McpAsync(bearer, "tools/list")).GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()!)];

    [Fact]
    public async Task A_webhook_delivery_reaches_events_list_over_mcp_as_ids_only() {
        await StartAsync();
        var bearer = await BearerAsync();

        using var first = await PostWebhookAsync(EventInboxContract.Delivery("e2e-1"));
        using var retry = await PostWebhookAsync(EventInboxContract.Delivery("e2e-1"));
        _clock.Advance(TimeSpan.FromSeconds(1));
        using var client = await PostWebhookAsync(EventInboxContract.AgentDelivery("e2e-2"));
        Assert.Equal(HttpStatusCode.NoContent, first.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, retry.StatusCode);

        var tools = await ToolNamesAsync(bearer);
        Assert.Contains("trmm_events_list", tools);
        var listResult = await McpAsync(bearer, "tools/call", "trmm_events_list");
        var text = Text(listResult);
        var list = JsonElement.Parse(text);

        Assert.Equal(TacticalRmmMcpTools.EventsUntrustedNotice, list.GetProperty("untrusted_data_notice").GetString());
        Assert.Equal("oldest_first", list.GetProperty("order").GetString());
        var events = list.GetProperty("events").EnumerateArray().ToList();
        Assert.Equal(2, events.Count);
        Assert.Equal("alert", events[0].GetProperty("record_type").GetString());
        Assert.Equal(24211, events[0].GetProperty("record_id").GetInt32());
        Assert.Equal("error", events[0].GetProperty("severity").GetString());
        Assert.Equal("check", events[0].GetProperty("alert_type").GetString());
        Assert.Equal(EventInboxContract.AgentId, events[0].GetProperty("agent_id").GetString());
        Assert.Equal("trmm_get_alert", events[0].GetProperty("read_with").GetProperty("tool").GetString());
        Assert.Equal(24211, events[0].GetProperty("read_with").GetProperty("arguments").GetProperty("id").GetInt32());
        Assert.Equal("new", events[0].GetProperty("status").GetString());
        Assert.Equal("trmm_get_agent", events[1].GetProperty("read_with").GetProperty("tool").GetString());
        Assert.Equal(EventInboxContract.AgentId, events[1].GetProperty("read_with").GetProperty("arguments").GetProperty("agent_id").GetString());
        Assert.DoesNotContain("MARKER", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Somebody", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Claim_and_complete_over_mcp_refuse_another_session_and_label_the_note() {
        await StartAsync();
        var alice = await BearerAsync();
        var bob = await BearerAsync();
        using var delivered = await PostWebhookAsync(EventInboxContract.Delivery("claim-1"));
        var id = (await CallAsync(alice, "trmm_events_list")).GetProperty("events")[0].GetProperty("id").GetString();

        var claimed = await CallAsync(alice, "trmm_events_claim", new { id });
        var refused = await McpAsync(bob, "tools/call", "trmm_events_claim", new { id });
        var refusedComplete = await McpAsync(bob, "tools/call", "trmm_events_complete", new { id });
        var tooLong = await McpAsync(alice, "tools/call", "trmm_events_complete", new { id, note = new string('x', 501) });
        var completed = await CallAsync(alice, "trmm_events_complete", new { id, note = "Re-read the ticket; nothing to do" });

        Assert.Equal("claimed", claimed.GetProperty("result").GetString());
        var claimer = claimed.GetProperty("event").GetProperty("claimed_by").GetString();
        Assert.StartsWith("session:", claimer, StringComparison.Ordinal);
        Assert.True(claimed.GetProperty("event").TryGetProperty("claim_expires_at", out _));
        Assert.True(IsError(refused));
        Assert.Contains($"claimed by {claimer}", Text(refused), StringComparison.Ordinal);
        Assert.True(IsError(refusedComplete));
        Assert.True(IsError(tooLong));
        Assert.Contains("500", Text(tooLong), StringComparison.Ordinal);
        Assert.Equal("completed", completed.GetProperty("result").GetString());
        Assert.NotNull(completed.GetProperty("untrusted_data_notice").GetString());
        var note = completed.GetProperty("event").GetProperty("note");
        Assert.True(note.GetProperty("caller_provided").GetBoolean());
        Assert.Equal("Re-read the ticket; nothing to do", note.GetProperty("text").GetString());
        Assert.Equal(0, (await CallAsync(alice, "trmm_events_list")).GetProperty("count").GetInt32());
        var all = await CallAsync(alice, "trmm_events_list", new { status = "completed" });
        Assert.Equal(id, all.GetProperty("events")[0].GetProperty("id").GetString());
    }

    [Fact]
    public async Task Events_list_filters_and_rejects_bad_input() {
        await StartAsync();
        var bearer = await BearerAsync();
        (await PostWebhookAsync(EventInboxContract.Delivery("f-1", objectId: 1))).Dispose();
        _clock.Advance(TimeSpan.FromMinutes(1));
        var since = _clock.GetUtcNow();
        (await PostWebhookAsync(EventInboxContract.Delivery("f-2", "alert.resolved", 2))).Dispose();
        _clock.Advance(TimeSpan.FromMinutes(1));
        (await PostWebhookAsync(EventInboxContract.Delivery("f-3", objectId: 3))).Dispose();

        static int[] Ids(JsonElement list) => [.. list.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("record_id").GetInt32())];

        var all = Ids(await CallAsync(bearer, "trmm_events_list"));
        var agents = Ids(await CallAsync(bearer, "trmm_events_list", new { type = "agent" }));
        var recent = Ids(await CallAsync(bearer, "trmm_events_list", new { since = since.ToString("O") }));
        Assert.Equal([1, 2, 3], all);
        Assert.Empty(agents);
        Assert.Equal([2, 3], recent);
        var page = await CallAsync(bearer, "trmm_events_list", new { limit = 1 });
        Assert.Equal([1], Ids(page));
        Assert.True(page.GetProperty("more_available").GetBoolean());
        Assert.True(IsError(await McpAsync(bearer, "tools/call", "trmm_events_list", new { type = "invoice" })));
        Assert.True(IsError(await McpAsync(bearer, "tools/call", "trmm_events_list", new { status = "done" })));
        Assert.True(IsError(await McpAsync(bearer, "tools/call", "trmm_events_list", new { since = "yesterday" })));
        Assert.True(IsError(await McpAsync(bearer, "tools/call", "trmm_events_list", new { limit = 0 })));
        Assert.True(IsError(await McpAsync(bearer, "tools/call", "trmm_events_claim", new { id = "ticket-1" })));
    }

    [Fact]
    public async Task Read_only_mode_still_allows_claim_and_complete() {
        await StartAsync(env: [("TRMM_READ_ONLY", "true")]);
        var bearer = await BearerAsync();
        using var delivered = await PostWebhookAsync(EventInboxContract.Delivery("ro-1"));
        var id = (await CallAsync(bearer, "trmm_events_list")).GetProperty("events")[0].GetProperty("id").GetString();

        Assert.Equal("claimed", (await CallAsync(bearer, "trmm_events_claim", new { id })).GetProperty("result").GetString());
        Assert.Equal("completed", (await CallAsync(bearer, "trmm_events_complete", new { id })).GetProperty("result").GetString());
    }

    [Fact]
    public async Task Without_the_webhook_secret_events_are_opt_in_and_explain_the_setup() {
        await StartAsync(env: [("TRMM_WEBHOOK_SECRET", null)]);
        var bearer = await BearerAsync();

        Assert.DoesNotContain("trmm_events_list", await ToolNamesAsync(bearer));
        await _app!.DisposeAsync();
        _app = null;

        await StartAsync(env: [("TRMM_WEBHOOK_SECRET", null), ("MCP_TOOLSETS", "default,events")]);
        bearer = await BearerAsync();
        var result = await CallAsync(bearer, "trmm_events_list");

        Assert.False(result.GetProperty("configured").GetBoolean());
        Assert.Contains("TRMM_WEBHOOK_SECRET", result.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Contains("/webhooks/tacticalrmm", result.GetProperty("next_step").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failing_inbox_still_acknowledges_the_delivery_and_evicts_the_cache() {
        await StartAsync(new ThrowingEventInbox());
        var cache = _app!.Services.GetRequiredService<TacticalRmmReadCache>();
        var tenant = TacticalRmmReadCache.TenantKey(_app.Services.GetRequiredService<TacticalRmmSettings>());
        var fetches = 0;
        Task<int> ReadTicket() => cache.GetOrFetchAsync(tenant, "session-1", TacticalRmmCacheTier.Reference,
            "GET /alerts/24211/", "", [TacticalRmmCacheTags.Alert(24211)], _ => Task.FromResult(++fetches), CancellationToken.None);
        await ReadTicket();

        using var response = await PostWebhookAsync(EventInboxContract.Delivery("fail-1"));
        await ReadTicket();

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(2, fetches);
        Assert.Equal(1, _app.Services.GetRequiredService<EventInboxMetrics>().Failed);
    }

    [Fact]
    public async Task An_oversized_delivery_is_acknowledged_evicts_tenant_wide_and_skips_the_inbox() {
        await StartAsync();
        var cache = _app!.Services.GetRequiredService<TacticalRmmReadCache>();
        var tenant = TacticalRmmReadCache.TenantKey(_app.Services.GetRequiredService<TacticalRmmSettings>());
        var fetches = 0;
        Task<int> ReadClient() => cache.GetOrFetchAsync(tenant, "session-1", TacticalRmmCacheTier.Entity,
            "GET /clients/99/", "", [TacticalRmmCacheTags.Client(99)], _ => Task.FromResult(++fetches), CancellationToken.None);
        await ReadClient();

        var items = Enumerable.Range(1, TacticalRmmWebhookEndpoint.MaxItemsPerDelivery + 1)
            .Select(i => EventInboxContract.Delivery("big-" + i, objectId: i));
        using var response = await PostWebhookAsync("[" + string.Join(",", items) + "]");
        await ReadClient();

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(2, fetches);
        Assert.Empty(await EventInboxContract.ListAsync(_app.Services.GetRequiredService<IEventInbox>(), EventInboxContract.All, tenant));
    }

    [Fact]
    public async Task Deliveries_are_not_kept_when_the_events_toolset_is_off() {
        await StartAsync(env: [("MCP_TOOLSETS", "core")]);

        using var response = await PostWebhookAsync(EventInboxContract.Delivery("off-1"));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var tenant = TacticalRmmReadCache.TenantKey(_app!.Services.GetRequiredService<TacticalRmmSettings>());
        Assert.Empty(await EventInboxContract.ListAsync(_app.Services.GetRequiredService<IEventInbox>(), EventInboxContract.All, tenant));
    }
}
