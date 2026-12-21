using System.Net;
using System.Text;
using System.Text.Json;
using TacticalRmmMcp.Modules.Mcp;
using Microsoft.AspNetCore.DataProtection;
using TacticalRmmMcp.Modules.TacticalRmm.RawApi;
using TacticalRmmMcp.Modules.TacticalRmm.Services;
using TacticalRmmMcp.Tests.TestDoubles;
using Xunit;

namespace TacticalRmmMcp.Tests;

public sealed class WriteReadBackTests {
    private const string AgentId = "AgentOneIdForTestsAbcdefghij1234";

    private static StubHttpHandler Tactical(Func<string, string, (HttpStatusCode Status, string Body)?> route) => new() {
        Responder = r => {
            var (status, body) = route(r.Method.Method, r.RequestUri!.PathAndQuery) ?? (HttpStatusCode.OK, "{}");
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    };

    private static async Task<(TacticalRmmTestHelpers.Fixture Fixture, TacticalRmmClient Client)> SignedInAsync(StubHttpHandler handler) {
        var fixture = await TacticalRmmTestHelpers.Fixture.CreateAsync(handler);
        await fixture.SignInAsync("knox_tok");
        return (fixture, (await fixture.Factory.CreateClientAsync(fixture.ContextAccessor.HttpContext))!);
    }

    private static JsonElement ReadBack(string toolResult) => JsonElement.Parse(toolResult).GetProperty("read_back");

    [Fact]
    public async Task Maintenance_mode_for_a_client_reports_the_agents_it_did_not_change() {
        var handler = Tactical((method, path) => (method, path) switch {
            ("GET", "/agents/?client=3") => (HttpStatusCode.OK, """
                [{"agent_id":"a1","hostname":"web-01","maintenance_mode":true},
                 {"agent_id":"a2","hostname":"web-02","maintenance_mode":false},
                 {"agent_id":"a3","hostname":"web-03","maintenance_mode":true}]
                """),
            _ => null
        });
        var (fixture, _) = await SignedInAsync(handler);
        await using var owned = fixture;

        var result = ReadBack(await TacticalRmmMcpTools.TrmmSetMaintenanceMode(fixture.Factory, fixture.ContextAccessor, fixture.Config,
            new ApiPolicy(new ApiPolicyOptions()), enabled: true, client_id: 3));

        Assert.Equal(3, result.GetProperty("checked").GetInt32());
        Assert.Equal(2, result.GetProperty("applied").GetInt32());
        var item = Assert.Single(result.GetProperty("not_applied_items").EnumerateArray());
        Assert.Equal("web-02", item.GetProperty("hostname").GetString());
    }

    [Fact]
    public async Task Maintenance_mode_for_one_agent_reads_that_agent_fresh() {
        var handler = Tactical((method, path) => (method, path) switch {
            ("GET", $"/agents/{AgentId}/") => (HttpStatusCode.OK, $$"""{"agent_id":"{{AgentId}}","hostname":"web-01","maintenance_mode":false}"""),
            _ => null
        });
        var (fixture, _) = await SignedInAsync(handler);
        await using var owned = fixture;

        var result = ReadBack(await TacticalRmmMcpTools.TrmmSetMaintenanceMode(fixture.Factory, fixture.ContextAccessor, fixture.Config,
            new ApiPolicy(new ApiPolicyOptions()), enabled: false, agent_id: AgentId));

        Assert.Equal(1, result.GetProperty("applied").GetInt32());
        Assert.Equal(0, result.GetProperty("not_applied").GetInt32());
        Assert.False(result.TryGetProperty("not_applied_items", out _));
    }

    [Fact]
    public async Task Resolving_alerts_reports_the_ones_still_unresolved() {
        var handler = Tactical((method, path) => (method, path) switch {
            ("GET", "/alerts/5/") => (HttpStatusCode.OK, """{"id":5,"resolved":true}"""),
            ("GET", "/alerts/6/") => (HttpStatusCode.OK, """{"id":6,"resolved":false}"""),
            _ => null
        });
        var (fixture, _) = await SignedInAsync(handler);
        await using var owned = fixture;

        var result = ReadBack(await TacticalRmmMcpTools.TrmmUpdateAlert(fixture.Factory, fixture.ContextAccessor, fixture.Config,
            new ApiPolicy(new ApiPolicyOptions()), [5, 6], "resolve"));

        Assert.Equal(2, result.GetProperty("checked").GetInt32());
        var item = Assert.Single(result.GetProperty("not_applied_items").EnumerateArray());
        Assert.Equal(6, item.GetProperty("id").GetInt32());
        Assert.False(item.GetProperty("resolved").GetBoolean());
    }

    [Fact]
    public async Task Alert_read_back_is_capped_and_failed_reads_are_reported_not_thrown() {
        var handler = Tactical((method, path) => method == "GET" && path == "/alerts/7/"
            ? (HttpStatusCode.InternalServerError, "{}")
            : method == "GET" && path.StartsWith("/alerts/", StringComparison.Ordinal) ? (HttpStatusCode.OK, """{"snoozed":false}""") : null);
        var (fixture, client) = await SignedInAsync(handler);
        await using var owned = fixture;
        var ids = Enumerable.Range(1, WriteReadBack.MaxAlerts + 10).ToArray();

        var result = await WriteReadBack.AlertsAsync(client, ids, "unsnooze", CancellationToken.None);

        Assert.Equal(WriteReadBack.MaxAlerts - 1, result["checked"]!.GetValue<int>());
        Assert.Equal(WriteReadBack.MaxAlerts - 1, result["applied"]!.GetValue<int>());
        Assert.Equal(11, result["unchecked"]!.GetValue<int>());
        Assert.Contains("couldn't be read back", result["error"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_confirmed_service_action_returns_its_read_back() {
        var handler = Tactical((method, path) => (method, path) switch {
            ("GET", $"/agents/{AgentId}/") => (HttpStatusCode.OK, $$"""{"agent_id":"{{AgentId}}","hostname":"web-01"}"""),
            ("GET", $"/services/{AgentId}/") => (HttpStatusCode.OK, """[{"name":"Spooler","status":"running"}]"""),
            _ => null
        });
        var (fixture, _) = await SignedInAsync(handler);
        await using var owned = fixture;
        var tokens = new ApiConfirmationTokens(DataProtectionProvider.Create("TacticalRmmMcp.Tests"),
            new MemoryApiConfirmationReplayStore(TimeProvider.System), TimeProvider.System);
        var policy = new ApiPolicy(new ApiPolicyOptions());

        var preview = JsonElement.Parse(await TacticalRmmMcpTools.TrmmServiceAction(fixture.Factory, fixture.ContextAccessor, fixture.Config, policy,
            AgentId, "Spooler", "restart", tokens: tokens));
        Assert.False(preview.TryGetProperty("read_back", out _));
        var ran = JsonElement.Parse(await TacticalRmmMcpTools.TrmmServiceAction(fixture.Factory, fixture.ContextAccessor, fixture.Config, policy,
            AgentId, "Spooler", "restart", confirm: true, confirmation_token: preview.GetProperty("confirmation_token").GetString(), tokens: tokens));

        Assert.True(ran.GetProperty("executed").GetBoolean());
        Assert.Equal(1, ran.GetProperty("read_back").GetProperty("applied").GetInt32());
    }

    [Theory]
    [InlineData("restart", "running", true)]
    [InlineData("start", "stopped", false)]
    [InlineData("stop", "stopped", true)]
    [InlineData("stop", "stop_pending", false)]
    public async Task A_service_action_reports_the_status_it_left_the_service_in(string verb, string status, bool applied) {
        var handler = Tactical((method, path) => (method, path) switch {
            ("GET", $"/services/{AgentId}/") => (HttpStatusCode.OK,
                $$"""[{"name":"Other","status":"running"},{"name":"Spooler","status":"{{status}}"}]"""),
            _ => null
        });
        var (fixture, client) = await SignedInAsync(handler);
        await using var owned = fixture;

        var result = await WriteReadBack.ServiceAsync(client, AgentId, "spooler", verb, CancellationToken.None);

        Assert.Equal(1, result["checked"]!.GetValue<int>());
        Assert.Equal(applied ? 0 : 1, result["not_applied"]!.GetValue<int>());
        if (!applied) {
            Assert.Equal(status, result["not_applied_items"]![0]!["status"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task A_missing_service_or_an_unreachable_agent_is_reported_as_unchecked() {
        var missing = Tactical((method, path) => method == "GET" ? (HttpStatusCode.OK, """[{"name":"Other","status":"running"}]""") : null);
        var offline = Tactical((method, path) => method == "GET" ? (HttpStatusCode.BadRequest, """{"detail":"Unable to contact the agent"}""") : null);
        var (missingFixture, missingClient) = await SignedInAsync(missing);
        await using var ownedMissing = missingFixture;
        var (offlineFixture, offlineClient) = await SignedInAsync(offline);
        await using var ownedOffline = offlineFixture;

        var notListed = await WriteReadBack.ServiceAsync(missingClient, AgentId, "Spooler", "start", CancellationToken.None);
        var failed = await WriteReadBack.ServiceAsync(offlineClient, AgentId, "Spooler", "start", CancellationToken.None);

        Assert.Equal(1, notListed["unchecked"]!.GetValue<int>());
        Assert.Equal(0, failed["checked"]!.GetValue<int>());
        Assert.Contains("read-back failed", failed["error"]!.GetValue<string>(), StringComparison.Ordinal);
    }
}
