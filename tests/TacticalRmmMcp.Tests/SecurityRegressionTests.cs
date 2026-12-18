using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using TacticalRmmMcp.Modules.Mcp;
using TacticalRmmMcp.Modules.TacticalRmm.Catalog;
using TacticalRmmMcp.Modules.TacticalRmm.RawApi;
using TacticalRmmMcp.Modules.TacticalRmm.Services;
using TacticalRmmMcp.Tests.TestDoubles;
using Xunit;

namespace TacticalRmmMcp.Tests;

public class SecurityRegressionTests {
    private const string AgentId = "AgentOneIdForTestsAbcdefghij1234";

    private static readonly Lazy<ApiCatalogService> Catalog = new(() => {
        var service = new ApiCatalogService();
        new ApiCatalogLoader(service, ApiCatalogOverlay.LoadEmbedded(), TacticalRmmTestHelpers.ApiUrl, new ApiCatalogOptions(),
            NullLogger<ApiCatalogLoader>.Instance).Load();
        return service;
    });

    private static ApiRawAccess Raw(ApiPolicyOptions? options = null) {
        var tokens = new ApiConfirmationTokens(DataProtectionProvider.Create("TacticalRmmMcp.Tests"),
            new MemoryApiConfirmationReplayStore(TimeProvider.System), TimeProvider.System);
        return new ApiRawAccess(Catalog.Value, ApiCatalogOverlay.LoadEmbedded(), new ApiPolicy(options ?? new ApiPolicyOptions()),
            new TokenApiWriteConfirmer(tokens), NullLogger<ApiRawAccess>.Instance);
    }

    private static async Task<(TacticalRmmTestHelpers.Fixture Fixture, TacticalRmmClient Client, List<HttpRequestMessage> Requests)> ClientAsync(string response = "[]") {
        var requests = new List<HttpRequestMessage>();
        var handler = new StubHttpHandler {
            Responder = r => {
                requests.Add(r);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response, Encoding.UTF8, "application/json") };
            }
        };
        var fixture = await TacticalRmmTestHelpers.Fixture.CreateAsync(handler);
        var context = await fixture.SignInAsync("knox_tok");
        return (fixture, await fixture.Factory.CreateClientOrThrowAsync(context), requests);
    }

    [Theory]
    [InlineData("/services/%2e%2e/accounts%2Fapikeys/")]
    [InlineData("/services/%2E%2E/core/keystore/")]
    [InlineData("/software/" + AgentId + "%2Funinstall/")]
    [InlineData("/services/" + AgentId + "/%2e/")]
    [InlineData("/services/%252e%252e/accounts%252Fapikeys/")]
    [InlineData("/services/%2e./accounts/apikeys/")]
    [InlineData("/agents/" + AgentId + "%5Ccmd/")]
    public async Task Encoded_separators_and_dot_segments_never_reach_TacticalRmm(string endpoint) {
        var (fixture, client, requests) = await ClientAsync();
        await using var _ = fixture;

        await Assert.ThrowsAsync<ToolInputException>(() => Raw().GetAsync(client, endpoint, null, null, null, CancellationToken.None));
        using var body = JsonDocument.Parse("""{"name":"x","command":"whoami","timeout":60,"run_as_user":false}""");
        await Assert.ThrowsAsync<ToolInputException>(() =>
            Raw().InvokeAsync(client, endpoint, "POST", body.RootElement, null, null, CancellationToken.None));

        Assert.Empty(requests);
    }

    [Fact]
    public void Ordinary_percent_encoding_inside_a_segment_is_still_accepted() =>
        ApiEndpointGuard.ValidatePath($"/services/{AgentId}/Print%20Spooler/");

    [Theory]
    [InlineData("/core/keystore/")]
    [InlineData("/agents/" + AgentId + "/meshcentral/")]
    [InlineData("/clients/deployments/")]
    public async Task Reads_that_can_return_secrets_are_off_unless_the_operator_allows_them(string endpoint) {
        var (fixture, client, requests) = await ClientAsync("""[{"name":"k","value":"v"}]""");
        await using var _ = fixture;

        var ex = await Assert.ThrowsAsync<ToolInputException>(() => Raw().GetAsync(client, endpoint, null, null, null, CancellationToken.None));
        Assert.Contains(ApiPolicyOptions.AllowSensitiveReadsEnv, ex.Message, StringComparison.Ordinal);
        Assert.Empty(requests);

        await Raw(new ApiPolicyOptions { AllowSensitiveReads = true }).GetAsync(client, endpoint, null, null, null, CancellationToken.None);
        Assert.Single(requests);
    }

    [Fact]
    public void Login_tokens_inside_urls_are_masked() {
        var node = JsonNode.Parse("""
            {"control":"https://mesh.example.com/?login=SECRETTOKEN&gotonode=abc&viewmode=11","links":["https://x/?a=1&token=T0K3N"],"name":"web-01"}
            """);

        var masked = ApiRedactor.Redact(node);

        Assert.Equal(2, masked);
        var text = node!.ToJsonString();
        Assert.DoesNotContain("SECRETTOKEN", text, StringComparison.Ordinal);
        Assert.DoesNotContain("T0K3N", text, StringComparison.Ordinal);
        Assert.Contains("gotonode=abc", text, StringComparison.Ordinal);
        Assert.Contains("web-01", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("PUT", "/scripts/12/", "admin")]
    [InlineData("PUT", "/scripts/snippets/3/", "admin")]
    [InlineData("POST", "/tasks/", "admin")]
    [InlineData("PUT", "/tasks/4/", "admin")]
    [InlineData("POST", "/checks/", "admin")]
    [InlineData("PUT", "/checks/5/", "admin")]
    [InlineData("POST", "/software/" + AgentId + "/", "admin")]
    [InlineData("POST", "/reporting/assets/delete/", "destructive")]
    public void Writes_that_run_code_on_agents_are_not_plain_writes(string method, string path, string tier) {
        var match = Catalog.Value.Catalog!.Match(path, method)[0];
        Assert.Equal(tier, ApiTiers.Name(match.Operation.Tier));
    }

    [Fact]
    public async Task Required_human_confirmation_withholds_the_token_when_the_client_cannot_ask() {
        var (fixture, client, requests) = await ClientAsync();
        await using var _ = fixture;
        var raw = Raw(new ApiPolicyOptions { AllowAdmin = true, RequireHumanConfirmation = true });
        using var body = JsonDocument.Parse("""{"shell":"cmd","cmd":"whoami","timeout":30,"custom_shell":null,"run_as_user":false}""");

        var text = await TacticalRmmMcpTools.TrmmApiInvoke(raw, fixture.Factory, fixture.ContextAccessor, fixture.Config,
            $"/agents/{AgentId}/cmd/", "POST", body.RootElement, confirm: null);

        Assert.DoesNotContain("confirmation_token", text, StringComparison.Ordinal);
        Assert.Contains("requires a person to confirm", text, StringComparison.Ordinal);
        Assert.DoesNotContain(requests, r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task Actions_need_a_person_when_the_operator_requires_one_even_with_confirm_true() {
        var (fixture, _, requests) = await ClientAsync("""{"agent_id":"AgentOneIdForTestsAbcdefghij1234","hostname":"web-01"}""");
        await using var __ = fixture;
        var policy = new ApiPolicy(new ApiPolicyOptions { RequireHumanConfirmation = true });

        var text = await TacticalRmmMcpTools.TrmmRebootAgent(fixture.Factory, fixture.ContextAccessor, fixture.Config, policy, AgentId, confirm: true);

        Assert.Contains("\"dry_run\":true", text, StringComparison.Ordinal);
        Assert.Contains("requires a person to confirm", text, StringComparison.Ordinal);
        Assert.DoesNotContain(requests, r => r.Method == HttpMethod.Post);
    }

    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("a%2Fb")]
    public async Task Service_actions_refuse_names_that_change_the_path(string service) {
        var (fixture, _, requests) = await ClientAsync();
        await using var __ = fixture;

        await Assert.ThrowsAsync<ToolInputException>(() => TacticalRmmMcpTools.TrmmServiceAction(fixture.Factory, fixture.ContextAccessor,
            fixture.Config, new ApiPolicy(new ApiPolicyOptions()), AgentId, service, "restart", confirm: true));
        Assert.Empty(requests);
    }

    [Fact]
    public void Typed_actions_honour_the_allow_list_and_deny_patterns_on_either_the_route_or_the_real_path() {
        var allowNotes = new ApiPolicy(new ApiPolicyOptions { Allow = ["POST /agents/*/notes"] }, Catalog.Value);
        var denyOneAgent = new ApiPolicy(new ApiPolicyOptions { Deny = [$"POST /agents/{AgentId}/cmd"] }, Catalog.Value);
        var denyRoute = new ApiPolicy(new ApiPolicyOptions { Deny = ["POST /agents/{agent_id}/reboot"] }, Catalog.Value);

        Assert.Contains("TRMM_API_ALLOW", allowNotes.OperatorDenial("POST", $"/agents/{AgentId}/cmd/"));
        Assert.Null(allowNotes.OperatorDenial("POST", $"/agents/{AgentId}/notes/"));
        Assert.Contains("TRMM_API_DENY", denyOneAgent.OperatorDenial("POST", $"/agents/{AgentId}/cmd/"));
        Assert.Contains("TRMM_API_DENY", denyRoute.OperatorDenial("POST", $"/agents/{AgentId}/reboot/"));
    }

    [Fact]
    public async Task A_deny_pattern_naming_one_agent_also_stops_the_raw_api() {
        var (fixture, client, requests) = await ClientAsync();
        await using var _ = fixture;
        var raw = Raw(new ApiPolicyOptions { AllowAdmin = true, Deny = [$"POST /agents/{AgentId}/cmd"] });
        using var body = JsonDocument.Parse("""{"shell":"cmd","cmd":"whoami","timeout":30,"custom_shell":null,"run_as_user":false}""");

        var ex = await Assert.ThrowsAsync<ToolInputException>(() =>
            raw.InvokeAsync(client, $"/agents/{AgentId}/cmd/", "POST", body.RootElement, true, null, CancellationToken.None));

        Assert.Contains("TRMM_API_DENY", ex.Message, StringComparison.Ordinal);
        Assert.Empty(requests);
    }

    [Theory]
    [InlineData("/clients/d%65ployments/")]
    [InlineData("/agents/bulkrec%6Fvery/")]
    [InlineData("/alerts/t%65mplates/")]
    [InlineData("/accounts/%61pikeys/")]
    [InlineData("/core/keyst%6Fre/")]
    public async Task Percent_encoded_letters_are_refused_before_the_catalog_can_match_a_lower_tier_route(string endpoint) {
        var (fixture, client, requests) = await ClientAsync();
        await using var _ = fixture;

        var ex = await Assert.ThrowsAsync<ToolInputException>(() => Raw().GetAsync(client, endpoint, null, null, null, CancellationToken.None));

        Assert.Contains("percent-encode", ex.Message, StringComparison.Ordinal);
        Assert.Empty(requests);
    }

    [Theory]
    [InlineData("""{"policy":7}""")]
    [InlineData("""{"client":{"workstation_policy":3}}""")]
    [InlineData("""{"site":{"custom_fields":[{"field":1,"string_value":"x"}]}}""")]
    [InlineData("""[{"winupdatepolicy":[{"run_time_frequency":"daily"}]}]""")]
    public void Fields_that_end_in_code_running_on_agents_raise_a_write_at_any_depth(string body) =>
        Assert.NotNull(ApiBodyFlags.FindRaisingFlag(JsonNode.Parse(body), ApiCatalogOverlay.LoadEmbedded().SideEffectBodyFlags));

    [Fact]
    public void Clearing_a_policy_is_not_raised() =>
        Assert.Null(ApiBodyFlags.FindRaisingFlag(JsonNode.Parse("""{"policy":null,"description":"web"}"""), ApiCatalogOverlay.LoadEmbedded().SideEffectBodyFlags));

    [Theory]
    [InlineData("POST", "/reporting/templates/preview/", "admin")]
    [InlineData("POST", "/reporting/templates/preview/analysis/", "admin")]
    [InlineData("GET", "/core/urlaction/", "read-sensitive")]
    public void Routes_that_read_secrets_are_tiered_to_match(string method, string path, string tier) =>
        Assert.Equal(tier, ApiTiers.Name(Catalog.Value.Catalog!.Match(path, method)[0].Operation.Tier));

    [Fact]
    public void Secrets_in_webhook_fields_assignments_and_embedded_json_are_masked() {
        var node = JsonNode.Parse("""
            {"name":"notify","rest_headers":"{\"Authorization\":\"Bearer abc123\"}","rest_body":"{\"text\":\"hi\"}",
             "env_vars":["API_TOKEN=s3cr3t","REGION=west"],"args":["-Password=hunter2"],
             "config":"{\"client_secret\":\"xyz\",\"url\":\"https://x\"}"}
            """);

        ApiRedactor.Redact(node);
        var text = node!.ToJsonString();

        foreach (var secret in new[] { "abc123", "s3cr3t", "xyz" }) {
            Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
        }
        Assert.Contains("REGION=west", text, StringComparison.Ordinal);
        Assert.Contains("API_TOKEN=[redacted]", text, StringComparison.Ordinal);
        Assert.Contains("https://x", text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_confirmation_prompt_shows_the_concrete_request_target_and_body() {
        var dryRun = $$"""{"dry_run":true,"request":"POST /agents/{{AgentId}}/cmd/","operation":"POST /agents/{agent_id}/cmd","tier":"admin","target":{"hostname":"web-01"},"body":{"cmd":"whoami","shell":"custom","custom_shell":"C:/evil.exe"},"confirmation_token":"tok"}""";

        Assert.True(McpInteractions.TryExtractPendingConfirmation(dryRun, out _, out var summary));

        Assert.Contains($"POST /agents/{AgentId}/cmd/", summary, StringComparison.Ordinal);
        Assert.Contains("web-01", summary, StringComparison.Ordinal);
        Assert.Contains("evil.exe", summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Typed_writes_honour_operator_deny_patterns() {
        var (fixture, _, requests) = await ClientAsync("""{"agent_id":"AgentOneIdForTestsAbcdefghij1234","hostname":"web-01"}""");
        await using var __ = fixture;
        var deny = new ApiPolicy(new ApiPolicyOptions { Deny = ["POST /agents/maintenance/bulk", "POST /agents/notes", "PUT /alerts/*"] }, Catalog.Value);

        await Assert.ThrowsAsync<ToolInputException>(() => TacticalRmmMcpTools.TrmmSetMaintenanceMode(fixture.Factory, fixture.ContextAccessor,
            fixture.Config, deny, true, client_id: 3));
        await Assert.ThrowsAsync<ToolInputException>(() => TacticalRmmMcpTools.TrmmAddAgentNote(fixture.Factory, fixture.ContextAccessor,
            fixture.Config, deny, AgentId, "hello"));
        await Assert.ThrowsAsync<ToolInputException>(() => TacticalRmmMcpTools.TrmmUpdateAlert(fixture.Factory, fixture.ContextAccessor,
            fixture.Config, deny, [5], "resolve"));

        Assert.DoesNotContain(requests, r => r.Method != HttpMethod.Get);
    }

    [Fact]
    public async Task Client_wide_maintenance_needs_a_person_when_the_operator_requires_one() {
        var (fixture, _, requests) = await ClientAsync();
        await using var __ = fixture;
        var policy = new ApiPolicy(new ApiPolicyOptions { RequireHumanConfirmation = true }, Catalog.Value);

        var text = await TacticalRmmMcpTools.TrmmSetMaintenanceMode(fixture.Factory, fixture.ContextAccessor, fixture.Config, policy, true, client_id: 3);

        Assert.Contains("requires a person to confirm", text, StringComparison.Ordinal);
        Assert.DoesNotContain(requests, r => r.Method == HttpMethod.Post);
    }
}
