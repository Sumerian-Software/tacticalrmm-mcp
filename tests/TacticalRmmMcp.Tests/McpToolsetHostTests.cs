using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using TacticalRmmMcp.Modules.AlertWorker;
using TacticalRmmMcp.Modules.Authentication.Services;
using TacticalRmmMcp.Modules.Common.Models;
using TacticalRmmMcp.Modules.Hosting;
using TacticalRmmMcp.Tests.TestDoubles;
using Xunit;

namespace TacticalRmmMcp.Tests;

[Collection("ProcessState")]
public sealed class McpToolsetHostTests : IAsyncLifetime {
    private const string TrmmUrl = "https://api.example.com";

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "tacticalrmm-mcp-toolsets-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, string?> _priorEnv = [];
    private readonly List<HttpRequestMessage> _trmmRequests = [];
    private readonly List<string?> _trmmBodies = [];
    private readonly bool _priorFallback = TokenStoreRuntime.DisableDefaultFallback;
    private WebApplication? _app;
    private HttpClient _client = null!;
    private string _bearer = "";

    private async Task StartAsync(params (string Name, string? Value)[] env) {
        Directory.CreateDirectory(_tempDir);
        SetEnv("TRMM_API_CATALOG", "off");
        SetEnv("TRMM_TOKEN_STORE_BACKEND", null);
        SetEnv("TRMM_DPKEY_DIR", Path.Combine(_tempDir, "dp-keys"));
        SetEnv("MCP_HTTP_STATELESS", null);
        SetEnv("MCP_ALLOW_OPEN_DCR", "1");
        SetEnv("MCP_DCR_INITIAL_ACCESS_TOKEN", null);
        SetEnv("MCP_DCR_ALLOWED_REDIRECT_URIS", "https://client.example/callback");
        foreach (var name in new[] { "MCP_TOOLSETS", "MCP_ENABLED_TOOLS", "TRMM_READ_ONLY" }) {
            SetEnv(name, null);
        }
        foreach (var (name, value) in env) {
            SetEnv(name, value);
        }

        var trmm = new StubHttpHandler {
            Responder = request => {
                _trmmRequests.Add(request);
                _trmmBodies.Add(request.Content?.ReadAsStringAsync().GetAwaiter().GetResult());
                var body = request.RequestUri!.AbsolutePath == "/agents/"
                    ? """[{"agent_id":"a1","hostname":"web-01","status":"online"},{"agent_id":"a2","hostname":"db-01","status":"offline"}]"""
                    : """{"id":5,"severity":"error"}""";
                return new HttpResponseMessage(HttpStatusCode.OK) {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
            }
        };
        _app = HttpHost.Build([], Config(), DateTime.UtcNow, "text", builder => {
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton<IHttpClientFactory>(new SingleHttpClientFactory(new HttpClient(trmm)));
        });
        await _app.StartAsync();
        _client = _app.GetTestClient();
        _bearer = (await _app.Services.GetRequiredService<ITokenStore>().CreateSessionAsync(
            "knox_access", "refresh", DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds())).AccessToken;
    }

    private AppConfig Config() => new() {
        AuthBaseUrl = "http://localhost",
        PublicBaseUrl = "http://localhost",
        HttpPort = 3000,
        TacticalRmm = new TacticalRmmSettings { Url = TrmmUrl, TokenStorePath = Path.Combine(_tempDir, "tokens.json") }
    };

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
        if (Directory.Exists(_tempDir)) {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private async Task<JsonElement> McpAsync(string method, string? tool = null, object? arguments = null) {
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
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _bearer);
        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        var data = body.Split('\n').Select(l => l.Trim())
            .LastOrDefault(l => l.StartsWith("data:", StringComparison.Ordinal))?["data:".Length..] ?? body;
        return JsonElement.Parse(data).GetProperty("result");
    }

    private async Task<Dictionary<string, JsonElement>> ToolsAsync() =>
        (await McpAsync("tools/list")).GetProperty("tools").EnumerateArray().ToDictionary(t => t.GetProperty("name").GetString()!);

    [Fact]
    public async Task The_alert_worker_reaches_this_server_as_an_ordinary_mcp_client() {
        await StartAsync(("MCP_TOOLSETS", "default"));
        var session = await _app!.Services.GetRequiredService<ITokenStore>().CreateSessionAsync("knox_worker", "",
            DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds(), "alert-worker", clientId: AlertWorkerOptions.ClientId);

        await using var host = await McpLoopbackToolHost.ConnectAsync(new Uri(_client.BaseAddress!, "/mcp"), session.AccessToken, _client,
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance, CancellationToken.None);
        var tools = await host.ListToolsAsync(CancellationToken.None);
        var (content, isError) = await host.CallAsync("trmm_list_agents", JsonElement.Parse("{}"), CancellationToken.None);

        Assert.Contains(tools, t => t.Name == "trmm_list_agents" && t.Parameters.ValueKind == JsonValueKind.Object);
        Assert.DoesNotContain(tools, t => t.Name == "trmm_run_command");
        Assert.False(isError, content);
        Assert.Contains("web-01", content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Tool_schemas_expose_no_injected_services() {
        await StartAsync(("MCP_TOOLSETS", "all"));

        var tools = await ToolsAsync();

        Assert.Contains("trmm_trigger_fire", tools.Keys);
        var leaked = tools
            .SelectMany(t => t.Value.GetProperty("inputSchema").TryGetProperty("properties", out var props)
                ? props.EnumerateObject().Select(p => (Tool: t.Key, Param: p.Name))
                : [])
            .Where(x => x.Param is "clock" or "server" or "progress" or "loggerFactory" or "httpContextAccessor" or "store" or "options"
                    or "policy" or "limits" or "tokens" or "confirmation" or "notifier" or "clientCredentials" or "appConfig" or "config"
                || x.Param.EndsWith("Factory", StringComparison.Ordinal) || x.Param.EndsWith("Store", StringComparison.Ordinal))
            .ToList();
        Assert.Empty(leaked);
        Assert.Equal(["content_hash", "id"],
            tools["trmm_proposal_approve"].GetProperty("inputSchema").GetProperty("properties").EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(["arguments", "reason", "tool"],
            tools["trmm_proposal_create"].GetProperty("inputSchema").GetProperty("properties").EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Default_toolsets_list_the_core_tools_without_opt_in_or_removed_ones() {
        await StartAsync();

        var tools = await ToolsAsync();

        Assert.Contains("trmm_auth_status", tools.Keys);
        Assert.Contains("trmm_list_agents", tools.Keys);
        Assert.Contains("trmm_list_alerts", tools.Keys);
        Assert.Contains("trmm_api_get", tools.Keys);
        Assert.DoesNotContain("trmm_run_command", tools.Keys);
        Assert.DoesNotContain("trmm_reboot_agent", tools.Keys);
        Assert.DoesNotContain("trmm_events_list", tools.Keys);
        Assert.DoesNotContain(McpToolsetsTests.RemovedTools, tools.ContainsKey);
        Assert.All(tools.Values, t => Assert.Contains(
            t.GetProperty("annotations").GetProperty("readOnlyHint").ValueKind, new[] { JsonValueKind.True, JsonValueKind.False }));
        var addNote = tools["trmm_add_agent_note"].GetProperty("annotations");
        Assert.False(addNote.GetProperty("readOnlyHint").GetBoolean());
        Assert.False(addNote.GetProperty("destructiveHint").GetBoolean());
        Assert.True(tools["trmm_list_agents"].GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
        Assert.Contains("agent_id", tools["trmm_add_agent_note"].GetProperty("inputSchema").GetProperty("properties").EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public async Task Opt_in_toolsets_and_enabled_tools_shape_the_list() {
        await StartAsync(("MCP_TOOLSETS", "core,actions"), ("MCP_ENABLED_TOOLS", "trmm_auth_status,trmm_run_command"));

        var tools = await ToolsAsync();

        Assert.Equal(["trmm_auth_status", "trmm_run_command"], tools.Keys.Order(StringComparer.Ordinal));
        Assert.True(tools["trmm_run_command"].GetProperty("annotations").GetProperty("destructiveHint").GetBoolean());
        var refused = await McpAsync("tools/call", "trmm_list_agents");
        Assert.True(refused.GetProperty("isError").GetBoolean());
        Assert.Contains("not enabled", refused.GetProperty("content")[0].GetProperty("text").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Read_only_mode_refuses_typed_writes_without_calling_TacticalRmm() {
        await StartAsync(("TRMM_READ_ONLY", "true"));

        var result = await McpAsync("tools/call", "trmm_add_agent_note", new { agent_id = "a1", note = "x" });

        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Contains("read-only", result.GetProperty("content")[0].GetProperty("text").GetString(), StringComparison.Ordinal);
        Assert.Empty(_trmmRequests);
        var read = await McpAsync("tools/call", "trmm_get_alert", new { id = 5 });
        Assert.False(read.TryGetProperty("isError", out var isError) && isError.GetBoolean());
    }

    [Fact]
    public async Task Tool_results_carry_risk_metadata() {
        await StartAsync();

        var read = await McpAsync("tools/call", "trmm_get_alert", new { id = 5 });
        var write = await McpAsync("tools/call", "trmm_update_alert", new { ids = new[] { 5 }, action = "resolve" });

        var readRisk = read.GetProperty("_meta").GetProperty("tacticalrmm/risk");
        Assert.Equal("read", readRisk.GetProperty("tier").GetString());
        Assert.True(readRisk.GetProperty("read_only").GetBoolean());
        var writeRisk = write.GetProperty("_meta").GetProperty("tacticalrmm/risk");
        Assert.Equal("write", writeRisk.GetProperty("tier").GetString());
        Assert.Equal("tacticalrmm", writeRisk.GetProperty("changes").GetString());
        Assert.False(writeRisk.GetProperty("read_only").GetBoolean());
        Assert.False(writeRisk.GetProperty("destructive").GetBoolean());
    }

    [Fact]
    public async Task Refused_calls_still_carry_risk_metadata() {
        await StartAsync(("TRMM_READ_ONLY", "true"));

        var refused = await McpAsync("tools/call", "trmm_update_alert", new { ids = new[] { 5 }, action = "resolve" });
        var invalid = await McpAsync("tools/call", "trmm_get_alert", new { id = "abc" });

        Assert.True(refused.GetProperty("isError").GetBoolean());
        Assert.Equal("write", refused.GetProperty("_meta").GetProperty("tacticalrmm/risk").GetProperty("tier").GetString());
        Assert.True(invalid.GetProperty("isError").GetBoolean());
        Assert.Equal("read", invalid.GetProperty("_meta").GetProperty("tacticalrmm/risk").GetProperty("tier").GetString());
    }

    [Theory]
    [InlineData("trmm_get_alert", "{}", "Invalid request: id is required.")]
    [InlineData("trmm_get_alert", """{"id":"abc"}""", "Invalid request: id must be an integer.")]
    [InlineData("trmm_list_alerts", """{"include_resolved":"yes"}""", "Invalid request: include_resolved must be a boolean.")]
    [InlineData("trmm_list_agents", """{"status":"busy"}""", "Invalid request: status must be online, offline or overdue")]
    [InlineData("trmm_get_agent", """{"agent_id":"web 01"}""", "Invalid request: agent_id must be a Tactical RMM agent id (the long id from trmm_list_agents), not a hostname")]
    public async Task Arguments_that_do_not_bind_are_refused_with_the_parameter_name(string tool, string arguments, string message) {
        await StartAsync();

        var result = await McpAsync("tools/call", tool, JsonElement.Parse(arguments));

        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Equal(message, result.GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Empty(_trmmRequests);
    }

    [Fact]
    public async Task Numbers_sent_as_strings_still_bind() {
        await StartAsync();

        var result = await McpAsync("tools/call", "trmm_get_alert", new { id = "5" });

        Assert.False(result.TryGetProperty("isError", out var isError) && isError.GetBoolean(), result.ToString());
        Assert.Equal("/alerts/5/", Assert.Single(_trmmRequests).RequestUri!.AbsolutePath);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("TRUE")]
    public async Task Booleans_sent_as_strings_bind(string sent) {
        await StartAsync();

        var result = await McpAsync("tools/call", "trmm_list_alerts", JsonElement.Parse($$"""{"include_resolved":"{{sent}}"}"""));

        Assert.False(result.TryGetProperty("isError", out var isError) && isError.GetBoolean(), result.ToString());
        var request = Assert.Single(_trmmRequests);
        Assert.Equal(HttpMethod.Patch, request.Method);
        Assert.Contains("\"resolvedFilter\":true", _trmmBodies.Single(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Agents_are_listed_for_a_client_and_filtered_by_status() {
        await StartAsync();

        var result = await McpAsync("tools/call", "trmm_list_agents", new { client_id = 3, status = "online" });

        var text = result.GetProperty("content")[0].GetProperty("text").GetString()!;
        Assert.Contains("web-01", text, StringComparison.Ordinal);
        Assert.DoesNotContain("db-01", text, StringComparison.Ordinal);
        var request = Assert.Single(_trmmRequests);
        Assert.Equal("/agents/", request.RequestUri!.AbsolutePath);
        Assert.Equal("?client=3", request.RequestUri.Query);
    }

    [Fact]
    public async Task An_invalid_toolset_stops_startup() {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(("MCP_TOOLSETS", "core,nope")));

        Assert.Contains("MCP_TOOLSETS", ex.Message, StringComparison.Ordinal);
    }
}
