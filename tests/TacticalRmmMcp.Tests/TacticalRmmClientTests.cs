using System.Net;
using System.Text;
using System.Text.Json;
using TacticalRmmMcp.Modules.Authentication.Services;
using TacticalRmmMcp.Modules.Common.Models;
using TacticalRmmMcp.Modules.Mcp;
using TacticalRmmMcp.Modules.TacticalRmm.RawApi;
using TacticalRmmMcp.Modules.TacticalRmm.Services;
using TacticalRmmMcp.Tests.TestDoubles;
using Xunit;

namespace TacticalRmmMcp.Tests;

public sealed class TacticalRmmClientTests {
    private sealed class Recorder {
        public List<HttpRequestMessage> Requests { get; } = [];
        public List<string?> Bodies { get; } = [];
        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ => Json("[]");

        public StubHttpHandler Handler => new() {
            Responder = r => {
                Requests.Add(r);
                Bodies.Add(r.Content?.ReadAsStringAsync().GetAwaiter().GetResult());
                return Respond(r);
            }
        };
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class CountingStore(ITokenStore inner) : ITokenStore {
        public int Updates { get; private set; }
        public long? LastExpiry { get; private set; }

        public string Backend => inner.Backend;
        public Task<Modules.Authentication.Models.IssuedTokens> CreateSessionAsync(string a, string? r, long e, string? p = null, bool d = false, string? c = null) => inner.CreateSessionAsync(a, r, e, p, d, c);
        public Task<Modules.Authentication.Models.UserTokenEntry?> GetTokenAsync(string t, CancellationToken c = default) => inner.GetTokenAsync(t, c);
        public Task<Modules.Authentication.Models.UserTokenEntry?> GetSessionAsync(string s, CancellationToken c = default) => inner.GetSessionAsync(s, c);
        public Task<Modules.Authentication.Models.UserTokenEntry?> GetDefaultTokenAsync(CancellationToken c = default) => inner.GetDefaultTokenAsync(c);
        public Task<bool> IsValidSessionAsync(string t, CancellationToken c = default) => inner.IsValidSessionAsync(t, c);

        public Task UpdateSessionTokensAsync(string s, string a, string r, long e) {
            Updates++;
            LastExpiry = e;
            return inner.UpdateSessionTokensAsync(s, a, r, e);
        }

        public Task<Modules.Authentication.Models.RefreshRedemption> RedeemRefreshTokenAsync(string r, CancellationToken c = default) => inner.RedeemRefreshTokenAsync(r, c);
        public Task<bool> InvalidateSessionAsync(string s) => inner.InvalidateSessionAsync(s);
        public Task<int> PruneExpiredAsync(CancellationToken c = default) => inner.PruneExpiredAsync(c);
        public Task<bool> HasValidTokensAsync(CancellationToken c = default) => inner.HasValidTokensAsync(c);
        public Task<int> GetSessionCountAsync(CancellationToken c = default) => inner.GetSessionCountAsync(c);
        public Task<int> GetActiveSessionCountAsync(CancellationToken c = default) => inner.GetActiveSessionCountAsync(c);
        public ValueTask<bool> CheckHealthAsync(CancellationToken c = default) => inner.CheckHealthAsync(c);
        public void Dispose() { }
    }

    [Fact]
    public async Task A_knox_session_sends_a_token_header() {
        var rec = new Recorder();
        await using var fixture = await TacticalRmmTestHelpers.Fixture.CreateAsync(rec.Handler);
        var client = await fixture.Factory.CreateClientOrThrowAsync(await fixture.SignInAsync("knox_abc"));

        await client.GetAsync<JsonElement>("/clients/");

        var request = Assert.Single(rec.Requests);
        Assert.Equal("Token", request.Headers.Authorization!.Scheme);
        Assert.Equal("knox_abc", request.Headers.Authorization.Parameter);
        Assert.False(request.Headers.Contains("X-API-KEY"));
        Assert.Equal("https://api.example.com/clients/", request.RequestUri!.ToString());
    }

    [Fact]
    public async Task Without_a_session_stdio_falls_back_to_the_api_key() {
        var rec = new Recorder();
        await using var fixture = await TacticalRmmTestHelpers.Fixture.CreateAsync(rec.Handler, apiKey: "KEY123");
        var client = await fixture.Factory.CreateClientOrThrowAsync(null);

        await client.GetAsync<JsonElement>("/clients/", new Dictionary<string, string> { ["a"] = "b c" });

        var request = Assert.Single(rec.Requests);
        Assert.Equal("KEY123", request.Headers.GetValues("X-API-KEY").Single());
        Assert.Null(request.Headers.Authorization);
        Assert.Equal("?a=b%20c", request.RequestUri!.Query);
        Assert.True(client.UsesApiKey);
    }

    [Fact]
    public async Task Without_a_session_or_api_key_there_is_no_client() {
        await using var fixture = await TacticalRmmTestHelpers.Fixture.CreateAsync(new Recorder().Handler);

        Assert.Null(await fixture.Factory.CreateClientAsync(null));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Factory.CreateClientOrThrowAsync(null));
    }

    [Fact]
    public async Task A_401_ends_the_session_and_says_so() {
        var rec = new Recorder { Respond = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized) };
        await using var fixture = await TacticalRmmTestHelpers.Fixture.CreateAsync(rec.Handler);
        var context = await fixture.SignInAsync("knox_dead");
        var sessionId = (string)context.Items[McpAuthenticationService.McpSessionIdContextKey]!;
        var client = await fixture.Factory.CreateClientOrThrowAsync(context);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => client.GetAsync<JsonElement>("/clients/"));

        Assert.Null(await fixture.TokenStore.GetSessionAsync(sessionId));
    }

    [Fact]
    public async Task Errors_keep_TacticalRmm_reasons_but_not_server_error_bodies() {
        var rec = new Recorder {
            Respond = r => r.RequestUri!.AbsolutePath == "/bad/"
                ? new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("\"Unable to contact the agent\"") }
                : r.RequestUri.AbsolutePath == "/forbidden/"
                    ? new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("""{"detail":"You do not have permission to perform this action."}""") }
                    : new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("Traceback secret") }
        };
        await using var fixture = await TacticalRmmTestHelpers.Fixture.CreateAsync(rec.Handler);
        var client = await fixture.Factory.CreateClientOrThrowAsync(await fixture.SignInAsync("k"));

        var bad = await Assert.ThrowsAsync<TacticalRmmApiException>(() => client.PostAsync<JsonElement>("/bad/", new { }));
        var forbidden = await Assert.ThrowsAsync<TacticalRmmApiException>(() => client.GetAsync<JsonElement>("/forbidden/"));
        var server = await Assert.ThrowsAsync<TacticalRmmApiException>(() => client.GetAsync<JsonElement>("/boom/"));

        Assert.Equal("POST /bad/ failed (400): Unable to contact the agent", bad.Message);
        Assert.Contains("You do not have permission", forbidden.Message, StringComparison.Ordinal);
        Assert.Equal("GET /boom/ failed (500).", server.Message);
    }

    [Fact]
    public async Task Use_slides_the_knox_expiry_at_most_once_per_client_and_not_when_recent() {
        var rec = new Recorder();
        var clock = new ManualTimeProvider();
        await using var fixture = await TacticalRmmTestHelpers.Fixture.CreateAsync(rec.Handler, time: clock);
        var store = new CountingStore(fixture.TokenStore);
        var auth = new McpAuthenticationService(store, Microsoft.Extensions.Logging.Abstractions.NullLogger<McpAuthenticationService>.Instance);
        var factory = new TacticalRmmClientFactory(fixture.Config.TacticalRmm, auth, store,
            new SingleHttpClientFactory(new HttpClient(rec.Handler)), Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance, null, clock);

        var context = await fixture.SignInAsync("k", clock.GetUtcNow().AddHours(1).ToUnixTimeMilliseconds());
        var client = await factory.CreateClientOrThrowAsync(context);
        await client.GetAsync<JsonElement>("/clients/");
        await client.GetAsync<JsonElement>("/clients/");

        Assert.Equal(1, store.Updates);
        Assert.Equal(clock.GetUtcNow().AddHours(5).ToUnixTimeMilliseconds(), store.LastExpiry);
        Assert.Equal(store.LastExpiry, auth.GetTokenExpiryFromContext(context));

        clock.Advance(TimeSpan.FromMinutes(5));
        await (await factory.CreateClientOrThrowAsync(context)).GetAsync<JsonElement>("/clients/");
        Assert.Equal(1, store.Updates);

        clock.Advance(TimeSpan.FromMinutes(6));
        await (await factory.CreateClientOrThrowAsync(context)).GetAsync<JsonElement>("/clients/");
        Assert.Equal(2, store.Updates);
    }

    [Fact]
    public async Task Api_key_clients_never_touch_the_token_store() {
        var rec = new Recorder();
        await using var fixture = await TacticalRmmTestHelpers.Fixture.CreateAsync(rec.Handler, apiKey: "K");
        var client = await fixture.Factory.CreateClientOrThrowAsync(null);

        await client.GetAsync<JsonElement>("/clients/");

        Assert.Equal(0, await fixture.TokenStore.GetSessionCountAsync());
    }

    [Theory]
    [InlineData("api.example.com", "example.com")]
    [InlineData("api.rmm.example.com", "example.com")]
    [InlineData("example.com", "example.com")]
    [InlineData("localhost", "localhost")]
    public void The_default_cookie_domain_drops_subdomains(string host, string expected) =>
        Assert.Equal(expected, TacticalRmmSettings.DefaultCookieDomain("https://" + host));

    [Fact]
    public void Auth_methods_parse_and_reject_unknown_ones() {
        Assert.Equal(TacticalRmmAuthMethods.All, AppConfig.ParseAuthMethods(null));
        Assert.Equal(["local"], AppConfig.ParseAuthMethods(" LOCAL ,local"));
        var ex = Assert.Throws<InvalidOperationException>(() => AppConfig.ParseAuthMethods("sso,ldap"));
        Assert.Contains("ldap", ex.Message, StringComparison.Ordinal);
    }

    private static async Task<(TacticalRmmTestHelpers.Fixture Fixture, Recorder Recorder)> ToolsAsync(Func<HttpRequestMessage, HttpResponseMessage>? respond = null) {
        var rec = new Recorder();
        if (respond is not null) {
            rec.Respond = respond;
        }
        var fixture = await TacticalRmmTestHelpers.Fixture.CreateAsync(rec.Handler);
        await fixture.SignInAsync("k");
        return (fixture, rec);
    }

    private static readonly ApiPolicy Writable = new(new ApiPolicyOptions());

    [Fact]
    public async Task List_alerts_sends_the_filters_as_a_patch_body_and_filters_by_agent() {
        var (fixture, rec) = await ToolsAsync(_ => Json("""[{"id":1,"agent_id":"AgentA1IdForTestsAbcdefghij12345","alert_time":"2026-01-01"},{"id":2,"agent_id":"AgentA2IdForTestsAbcdefghij12345","alert_time":"2026-01-02"}]"""));
        await using var _ = fixture;

        var text = await TacticalRmmMcpTools.TrmmListAlerts(fixture.Factory, fixture.ContextAccessor, fixture.Config,
            severity: "error, warning", client_id: 3, agent_id: "AgentA1IdForTestsAbcdefghij12345", days: 7);

        var request = Assert.Single(rec.Requests);
        Assert.Equal(HttpMethod.Patch, request.Method);
        Assert.Equal("/alerts/", request.RequestUri!.AbsolutePath);
        var body = JsonElement.Parse(rec.Bodies.Single()!);
        Assert.False(body.GetProperty("resolvedFilter").GetBoolean());
        Assert.False(body.GetProperty("snoozedFilter").GetBoolean());
        Assert.Equal(["error", "warning"], body.GetProperty("severityFilter").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(3, body.GetProperty("clientFilter")[0].GetInt32());
        Assert.Equal(7, body.GetProperty("timeFilter").GetInt32());
        var alerts = JsonElement.Parse(text).GetProperty("alerts");
        Assert.Equal(1, Assert.Single(alerts.EnumerateArray()).GetProperty("id").GetInt32());
        await Assert.ThrowsAsync<ToolInputException>(() => TacticalRmmMcpTools.TrmmListAlerts(fixture.Factory, fixture.ContextAccessor, fixture.Config, severity: "fatal"));
    }

    [Fact]
    public async Task Update_alert_uses_put_for_one_alert_and_bulk_for_several() {
        var (fixture, rec) = await ToolsAsync(_ => Json("\"ok\""));
        await using var _ = fixture;

        await TacticalRmmMcpTools.TrmmUpdateAlert(fixture.Factory, fixture.ContextAccessor, fixture.Config, Writable, [7], "snooze", snooze_days: 2);
        await TacticalRmmMcpTools.TrmmUpdateAlert(fixture.Factory, fixture.ContextAccessor, fixture.Config, Writable, [7, 8], "resolve");
        await TacticalRmmMcpTools.TrmmUpdateAlert(fixture.Factory, fixture.ContextAccessor, fixture.Config, Writable, [7, 8], "unsnooze");

        var writes = Writes(rec);
        Assert.Equal(HttpMethod.Put, writes[0].Request.Method);
        Assert.Equal("/alerts/7/", writes[0].Request.RequestUri!.AbsolutePath);
        Assert.Equal("""{"type":"snooze","snooze_days":2}""", writes[0].Body);
        Assert.Equal("/alerts/bulk/", writes[1].Request.RequestUri!.AbsolutePath);
        Assert.Equal("""{"bulk_action":"resolve","alerts":[7,8]}""", writes[1].Body);
        Assert.Equal(["/alerts/7/", "/alerts/8/"], writes.Skip(2).Select(w => w.Request.RequestUri!.AbsolutePath));
        await Assert.ThrowsAsync<ToolInputException>(() =>
            TacticalRmmMcpTools.TrmmUpdateAlert(fixture.Factory, fixture.ContextAccessor, fixture.Config, Writable, [7], "snooze"));
        await Assert.ThrowsAsync<ToolInputException>(() =>
            TacticalRmmMcpTools.TrmmUpdateAlert(fixture.Factory, fixture.ContextAccessor, fixture.Config, Writable, [7], "delete"));
    }

    [Fact]
    public async Task Run_command_previews_without_confirm_and_runs_with_it() {
        var (fixture, rec) = await ToolsAsync(r => r.Method == HttpMethod.Get
            ? Json("""{"agent_id":"AgentOneIdForTestsAbcdefghij1234","hostname":"web-01"}""")
            : Json("\"nt authority\\\\system\""));
        await using var _ = fixture;

        var tokens = ActionTokens();
        var preview = JsonElement.Parse(await TacticalRmmMcpTools.TrmmRunCommand(fixture.Factory, fixture.ContextAccessor, fixture.Config, Writable,
            "AgentOneIdForTestsAbcdefghij1234", "whoami", "cmd", timeout: 45, tokens: tokens));

        Assert.True(preview.GetProperty("dry_run").GetBoolean());
        Assert.Contains("web-01", preview.GetProperty("action").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain(rec.Requests, r => r.Method == HttpMethod.Post);

        var ran = JsonElement.Parse(await TacticalRmmMcpTools.TrmmRunCommand(fixture.Factory, fixture.ContextAccessor, fixture.Config, Writable,
            "AgentOneIdForTestsAbcdefghij1234", "whoami", "cmd", timeout: 45, confirm: true,
            confirmation_token: preview.GetProperty("confirmation_token").GetString(), tokens: tokens));

        Assert.True(ran.GetProperty("executed").GetBoolean());
        var post = Assert.Single(rec.Requests, r => r.Method == HttpMethod.Post);
        Assert.Equal("/agents/AgentOneIdForTestsAbcdefghij1234/cmd/", post.RequestUri!.AbsolutePath);
        var body = JsonElement.Parse(rec.Bodies[rec.Requests.IndexOf(post)]!);
        Assert.Equal("cmd", body.GetProperty("shell").GetString());
        Assert.Equal("whoami", body.GetProperty("cmd").GetString());
        Assert.Equal(45, body.GetProperty("timeout").GetInt32());
        Assert.False(body.GetProperty("run_as_user").GetBoolean());
    }

    [Fact]
    public async Task Confirm_without_the_previews_token_only_previews() {
        var (fixture, rec) = await ToolsAsync(r => r.Method == HttpMethod.Get
            ? Json("""{"agent_id":"AgentOneIdForTestsAbcdefghij1234","hostname":"web-01"}""")
            : Json("\"ok\""));
        await using var _ = fixture;
        var tokens = ActionTokens();

        var direct = JsonElement.Parse(await TacticalRmmMcpTools.TrmmRunCommand(fixture.Factory, fixture.ContextAccessor, fixture.Config, Writable,
            "AgentOneIdForTestsAbcdefghij1234", "whoami", "cmd", confirm: true, tokens: tokens));
        Assert.True(direct.GetProperty("dry_run").GetBoolean());
        Assert.False(string.IsNullOrEmpty(direct.GetProperty("confirmation_token").GetString()));

        var other = JsonElement.Parse(await TacticalRmmMcpTools.TrmmRunCommand(fixture.Factory, fixture.ContextAccessor, fixture.Config, Writable,
            "AgentOneIdForTestsAbcdefghij1234", "hostname", "cmd", confirm: true,
            confirmation_token: direct.GetProperty("confirmation_token").GetString(), tokens: tokens));
        Assert.True(other.GetProperty("dry_run").GetBoolean());
        Assert.Contains("different action", other.GetProperty("next_step").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain(rec.Requests, r => r.Method == HttpMethod.Post);

        var token = direct.GetProperty("confirmation_token").GetString();
        var ran = JsonElement.Parse(await TacticalRmmMcpTools.TrmmRunCommand(fixture.Factory, fixture.ContextAccessor, fixture.Config, Writable,
            "AgentOneIdForTestsAbcdefghij1234", "whoami", "cmd", confirm: true, confirmation_token: token, tokens: tokens));
        Assert.True(ran.GetProperty("executed").GetBoolean());

        var again = JsonElement.Parse(await TacticalRmmMcpTools.TrmmRunCommand(fixture.Factory, fixture.ContextAccessor, fixture.Config, Writable,
            "AgentOneIdForTestsAbcdefghij1234", "whoami", "cmd", confirm: true, confirmation_token: token, tokens: tokens));
        Assert.True(again.GetProperty("dry_run").GetBoolean());
        Assert.Contains("already used", again.GetProperty("next_step").GetString(), StringComparison.Ordinal);
        Assert.Single(rec.Requests, r => r.Method == HttpMethod.Post);
    }

    private static List<(HttpRequestMessage Request, string? Body)> Writes(Recorder rec) =>
        [.. rec.Requests.Zip(rec.Bodies).Where(x => x.First.Method != HttpMethod.Get)];

    private static ApiConfirmationTokens ActionTokens() =>
        new(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("TacticalRmmMcp.Tests"),
            new MemoryApiConfirmationReplayStore(TimeProvider.System), TimeProvider.System);

    [Fact]
    public async Task Actions_honour_read_only_and_operator_denials_before_calling_TacticalRmm() {
        var (fixture, rec) = await ToolsAsync();
        await using var _ = fixture;

        await Assert.ThrowsAsync<ToolInputException>(() => TacticalRmmMcpTools.TrmmRebootAgent(fixture.Factory, fixture.ContextAccessor, fixture.Config,
            new ApiPolicy(new ApiPolicyOptions { ReadOnly = true }), "AgentOneIdForTestsAbcdefghij1234", confirm: true));
        await Assert.ThrowsAsync<ToolInputException>(() => TacticalRmmMcpTools.TrmmRunCommand(fixture.Factory, fixture.ContextAccessor, fixture.Config,
            new ApiPolicy(new ApiPolicyOptions { Deny = ["POST /agents/*/cmd"] }), "AgentOneIdForTestsAbcdefghij1234", "whoami", "cmd", confirm: true));
        await Assert.ThrowsAsync<ToolInputException>(() => TacticalRmmMcpTools.TrmmRunCommand(fixture.Factory, fixture.ContextAccessor, fixture.Config,
            Writable, "AgentOneIdForTestsAbcdefghij1234", "whoami", "zsh", confirm: true));
        await Assert.ThrowsAsync<ToolInputException>(() => TacticalRmmMcpTools.TrmmServiceAction(fixture.Factory, fixture.ContextAccessor, fixture.Config,
            Writable, "AgentOneIdForTestsAbcdefghij1234", "spooler/../x", "restart", confirm: true));

        Assert.Empty(rec.Requests);
    }

    [Fact]
    public async Task Reboot_now_posts_and_a_scheduled_reboot_patches_the_local_time() {
        var (fixture, rec) = await ToolsAsync(r => r.Method == HttpMethod.Get ? Json("""{"hostname":"h"}""") : Json("\"ok\""));
        await using var _ = fixture;

        var tokens = ActionTokens();
        async Task RebootAsync(string? at) {
            var preview = JsonElement.Parse(await TacticalRmmMcpTools.TrmmRebootAgent(fixture.Factory, fixture.ContextAccessor, fixture.Config, Writable,
                "AgentOneIdForTestsAbcdefghij1234", at: at, tokens: tokens));
            await TacticalRmmMcpTools.TrmmRebootAgent(fixture.Factory, fixture.ContextAccessor, fixture.Config, Writable, "AgentOneIdForTestsAbcdefghij1234",
                at: at, confirm: true, confirmation_token: preview.GetProperty("confirmation_token").GetString(), tokens: tokens);
        }
        await RebootAsync(null);
        await RebootAsync("2026-12-20T22:30");

        var writes = rec.Requests.Where(r => r.Method != HttpMethod.Get).ToList();
        Assert.Equal([HttpMethod.Post, HttpMethod.Patch], writes.Select(r => r.Method));
        Assert.All(writes, r => Assert.Equal("/agents/AgentOneIdForTestsAbcdefghij1234/reboot/", r.RequestUri!.AbsolutePath));
        Assert.Contains("""{"datetime":"2026-12-20T22:30"}""", rec.Bodies, StringComparer.Ordinal);
        await Assert.ThrowsAsync<ToolInputException>(() =>
            TacticalRmmMcpTools.TrmmRebootAgent(fixture.Factory, fixture.ContextAccessor, fixture.Config, Writable, "AgentOneIdForTestsAbcdefghij1234", at: "tomorrow", confirm: true));
    }

    [Fact]
    public async Task Maintenance_mode_targets_one_agent_or_a_site_or_client() {
        var (fixture, rec) = await ToolsAsync(_ => Json("\"ok\""));
        await using var _ = fixture;

        await TacticalRmmMcpTools.TrmmSetMaintenanceMode(fixture.Factory, fixture.ContextAccessor, fixture.Config, Writable, true, agent_id: "AgentOneIdForTestsAbcdefghij1234");
        await TacticalRmmMcpTools.TrmmSetMaintenanceMode(fixture.Factory, fixture.ContextAccessor, fixture.Config, Writable, false, site_id: 4);
        await TacticalRmmMcpTools.TrmmSetMaintenanceMode(fixture.Factory, fixture.ContextAccessor, fixture.Config, Writable, true, client_id: 2);

        var writes = Writes(rec);
        Assert.Equal((HttpMethod.Put, "/agents/AgentOneIdForTestsAbcdefghij1234/"), (writes[0].Request.Method, writes[0].Request.RequestUri!.AbsolutePath));
        Assert.Equal("""{"maintenance_mode":true}""", writes[0].Body);
        Assert.Equal("/agents/maintenance/bulk/", writes[1].Request.RequestUri!.AbsolutePath);
        Assert.Equal("""{"type":"Site","id":4,"action":false}""", writes[1].Body);
        Assert.Equal("""{"type":"Client","id":2,"action":true}""", writes[2].Body);
        await Assert.ThrowsAsync<ToolInputException>(() =>
            TacticalRmmMcpTools.TrmmSetMaintenanceMode(fixture.Factory, fixture.ContextAccessor, fixture.Config, Writable, true, agent_id: "a", site_id: 1));
    }

    [Theory]
    [InlineData("web 01")]
    [InlineData("../../core/settings")]
    [InlineData("")]
    [InlineData("a/b")]
    [InlineData("trmm-win01")]
    [InlineData("DESKTOP-ABC1234")]
    public void Agent_ids_reject_hostnames_and_paths(string raw) =>
        Assert.Throws<ToolInputException>(() => TacticalRmmMcpTools.AgentId(raw));

    [Fact]
    public void Agent_ids_accept_tactical_rmm_ids() =>
        Assert.Equal("DnWhRgNaKbCuzMsbDcvIvSAOeLJXQRgLwRMNaSmS", TacticalRmmMcpTools.AgentId(" DnWhRgNaKbCuzMsbDcvIvSAOeLJXQRgLwRMNaSmS "));
}
