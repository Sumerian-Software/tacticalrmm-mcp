using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using TacticalRmmMcp.Modules.TacticalRmm.Catalog;
using TacticalRmmMcp.Modules.TacticalRmm.RawApi;
using TacticalRmmMcp.Modules.TacticalRmm.Services;
using TacticalRmmMcp.Tests.TestDoubles;
using Xunit;

namespace TacticalRmmMcp.Tests;

public sealed class ApiCatalogTests {
    private static readonly Lazy<ApiCatalogService> Loaded = new(() => Load(new ApiCatalogOptions()));

    private static ApiCatalogService Load(ApiCatalogOptions options) {
        var service = new ApiCatalogService();
        new ApiCatalogLoader(service, ApiCatalogOverlay.LoadEmbedded(), TacticalRmmTestHelpers.ApiUrl, options,
            NullLogger<ApiCatalogLoader>.Instance).Load();
        return service;
    }

    private static ApiCatalog Catalog => Loaded.Value.Catalog!;

    private static ApiOperation Op(string id) => Catalog.Get(id) ?? throw new InvalidOperationException($"{id} is not in the catalog");

    [Fact]
    public void The_bundled_spec_loads_every_operation() {
        var status = Loaded.Value.Status;

        Assert.Equal("loaded", status.State);
        Assert.Equal("bundled", status.Source);
        Assert.Equal(339, Catalog.Operations.Count);
        Assert.All(Catalog.Operations, op => Assert.True(op.Path == "/" || !op.Path.EndsWith('/'), op.Id));
        Assert.Equal(Catalog.Operations.Count, Catalog.Operations.Select(o => o.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void A_spec_file_replaces_the_bundled_spec_and_a_missing_one_fails_cleanly() {
        var missing = Load(new ApiCatalogOptions { SpecFile = Path.Combine(Path.GetTempPath(), "no-such-spec-" + Guid.NewGuid().ToString("N") + ".json") });

        Assert.Null(missing.Catalog);
        Assert.Equal("unavailable", missing.Status.State);
        Assert.Contains("does not exist", missing.Status.LastError, StringComparison.Ordinal);

        var path = Path.Combine(Path.GetTempPath(), "spec-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, """{"openapi":"3.0.3","paths":{"/clients/":{"get":{"tags":["clients"],"summary":"Get clients"}}}}""");
        try {
            var custom = Load(new ApiCatalogOptions { SpecFile = path });
            Assert.Equal("file", custom.Status.Source);
            Assert.Equal("GET /clients", Assert.Single(custom.Catalog!.Operations).Id);
        } finally {
            File.Delete(path);
        }
    }

    [Fact]
    public void The_overlay_parses() {
        var overlay = ApiCatalogOverlay.LoadEmbedded();

        Assert.NotEmpty(overlay.Blocked);
        Assert.NotEmpty(overlay.TierOverrides);
        Assert.False(string.IsNullOrEmpty(overlay.Hash));
    }

    [Theory]
    [InlineData("GET /api/v3/checkrunner", "blocked")]
    [InlineData("POST /api/v3/checkin", "blocked")]
    [InlineData("POST /accounts/ssoproviders/token", "blocked")]
    [InlineData("POST /v2/login", "blocked")]
    [InlineData("GET /accounts/apikeys", "blocked")]
    [InlineData("POST /agents/{agent_id}/checks", "blocked")]
    [InlineData("POST /agents/{agent_id}/tasks", "blocked")]
    [InlineData("POST /automation/policies/{policy}/checks", "blocked")]
    [InlineData("POST /automation/policies/{policy}/tasks", "blocked")]
    [InlineData("POST /checks", "admin")]
    [InlineData("POST /tasks", "admin")]
    [InlineData("POST /agents/{agent_id}/cmd", "admin")]
    [InlineData("POST /agents/{agent_id}/runscript", "admin")]
    [InlineData("POST /agents/{agent_id}/reboot", "admin")]
    [InlineData("PATCH /alerts", "read")]
    [InlineData("PATCH /logs/audit", "read-sensitive")]
    [InlineData("GET /agents", "read")]
    [InlineData("GET /core/keystore", "read-sensitive")]
    [InlineData("GET /agents/{agent_id}/meshcentral", "read-sensitive")]
    [InlineData("GET /core/clearcache", "admin")]
    [InlineData("PUT /core/settings", "admin")]
    [InlineData("DELETE /clients/{id}", "destructive")]
    [InlineData("POST /agents/notes", "write")]
    [InlineData("POST /services/{agent_id}/{svcname}", "side-effect")]
    public void Operations_get_the_tier_the_overlay_gives_them(string id, string tier) =>
        Assert.Equal(tier, ApiTiers.Name(Op(id).Tier));

    [Fact]
    public void Enum_fields_are_strings_and_bodies_must_use_one_of_their_values() {
        var op = Op("PUT /winupdate/{id}");
        var schema = Catalog.Data.Schemas[op.Body.Schema!];
        Assert.Equal("string<inherit|approve|ignore|nothing>", schema.Fields.Single(f => f.Name == "action").Type);

        Assert.NotNull(ApiBodyValidator.Validate(op, Catalog.Data, System.Text.Json.Nodes.JsonNode.Parse("""{"action":"approve"}""")));
        var refused = Assert.Throws<ToolInputException>(() =>
            ApiBodyValidator.Validate(op, Catalog.Data, System.Text.Json.Nodes.JsonNode.Parse("""{"action":"aprove"}""")));
        Assert.Contains("must be one of inherit, approve, ignore, nothing", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Lookups_ignore_case_and_trailing_slashes_and_concrete_paths_match_templates() {
        Assert.Equal("GET /clients/{id}", Op("get /clients/{id}/").Id);
        var match = Catalog.Match("/agents/AbCdEf123456789012345/checks/", "GET")[0];
        Assert.Equal("GET /agents/{agent_id}/checks", match.Operation.Id);
        Assert.Equal("AbCdEf123456789012345", match.PathValues["agent_id"]);
    }

    [Fact]
    public void Search_finds_operations_by_meaning() {
        var hits = Catalog.Search("agent processes");

        Assert.Contains(hits, h => h.Operation.Path.Contains("processes", StringComparison.Ordinal));
    }

    private static ApiRawAccess Raw(ApiPolicyOptions? options = null) {
        var tokens = new ApiConfirmationTokens(DataProtectionProvider.Create("TacticalRmmMcp.Tests"),
            new MemoryApiConfirmationReplayStore(TimeProvider.System), TimeProvider.System);
        return new ApiRawAccess(Loaded.Value, ApiCatalogOverlay.LoadEmbedded(), new ApiPolicy(options ?? new ApiPolicyOptions()),
            new TokenApiWriteConfirmer(tokens), NullLogger<ApiRawAccess>.Instance);
    }

    private static async Task<(TacticalRmmTestHelpers.Fixture Fixture, TacticalRmmClient Client, List<HttpRequestMessage> Requests, List<string?> Bodies)> ClientAsync(string response = "[]") {
        var requests = new List<HttpRequestMessage>();
        var bodies = new List<string?>();
        var handler = new StubHttpHandler {
            Responder = r => {
                requests.Add(r);
                bodies.Add(r.Content?.ReadAsStringAsync().GetAwaiter().GetResult());
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response, Encoding.UTF8, "application/json") };
            }
        };
        var fixture = await TacticalRmmTestHelpers.Fixture.CreateAsync(handler);
        var context = await fixture.SignInAsync("knox_tok");
        return (fixture, await fixture.Factory.CreateClientOrThrowAsync(context), requests, bodies);
    }

    [Fact]
    public async Task Api_get_reads_an_allowed_path_and_redacts_secrets() {
        var (fixture, client, requests, _) = await ClientAsync("""[{"id":1,"name":"Acme","api_key":"supersecret"}]""");
        await using var _ = fixture;

        var text = await Raw().GetAsync(client, "/clients/", null, null, null, CancellationToken.None);

        Assert.Equal("/clients/", Assert.Single(requests).RequestUri!.AbsolutePath);
        Assert.Contains("Acme", text, StringComparison.Ordinal);
        Assert.DoesNotContain("supersecret", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/api/v3/checkrunner/")]
    [InlineData("/accounts/apikeys/")]
    public async Task Api_get_refuses_blocked_paths_without_calling_TacticalRmm(string path) {
        var (fixture, client, requests, _) = await ClientAsync();
        await using var _ = fixture;

        var ex = await Assert.ThrowsAsync<ToolInputException>(() => Raw().GetAsync(client, path, null, null, null, CancellationToken.None));

        Assert.Contains("not allowed", ex.Message, StringComparison.Ordinal);
        Assert.Empty(requests);
    }

    [Theory]
    [InlineData("clients/")]
    [InlineData("https://evil.example/clients/")]
    [InlineData("/clients/../core/settings/")]
    [InlineData("/clients")]
    public void Endpoint_guard_refuses_malformed_paths(string path) =>
        Assert.Throws<ToolInputException>(() => ApiEndpointGuard.ValidatePath(path));

    [Fact]
    public async Task Api_invoke_runs_a_query_patch_at_once() {
        var (fixture, client, requests, bodies) = await ClientAsync();
        await using var _ = fixture;

        using var body = JsonDocument.Parse("""{"severityFilter":["error"]}""");
        var text = await Raw().InvokeAsync(client, "/alerts/", "PATCH", body.RootElement, null, null, CancellationToken.None);

        Assert.Contains("\"executed\":true", text, StringComparison.Ordinal);
        Assert.Equal(HttpMethod.Patch, Assert.Single(requests).Method);
        Assert.Contains("severityFilter", bodies.Single(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Api_invoke_refuses_remote_execution_unless_admin_is_allowed_and_then_needs_confirmation() {
        var (fixture, client, requests, _) = await ClientAsync();
        await using var _ = fixture;
        using var body = JsonDocument.Parse("""{"shell":"cmd","cmd":"whoami","timeout":30,"run_as_user":false}""");

        var refused = await Assert.ThrowsAsync<ToolInputException>(() =>
            Raw().InvokeAsync(client, "/agents/AbCdEf123456789012345/cmd/", "POST", body.RootElement, null, null, CancellationToken.None));
        Assert.Contains("TRMM_API_ALLOW_ADMIN", refused.Message, StringComparison.Ordinal);

        var raw = Raw(new ApiPolicyOptions { AllowAdmin = true });
        var dryRun = JsonElement.Parse(await raw.InvokeAsync(client, "/agents/AbCdEf123456789012345/cmd/", "POST", body.RootElement, null, null, CancellationToken.None));
        Assert.True(dryRun.GetProperty("dry_run").GetBoolean());
        Assert.Equal("admin", dryRun.GetProperty("tier").GetString());
        Assert.DoesNotContain(requests, r => r.Method == HttpMethod.Post);

        var token = dryRun.GetProperty("confirmation_token").GetString();
        var executed = JsonElement.Parse(await raw.InvokeAsync(client, "/agents/AbCdEf123456789012345/cmd/", "POST", body.RootElement, true, token, CancellationToken.None));
        Assert.True(executed.GetProperty("executed").GetBoolean());
        Assert.Single(requests, r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/agents/AbCdEf123456789012345/cmd/");
    }

    [Fact]
    public async Task Read_only_mode_refuses_every_write_including_query_patches() {
        var (fixture, client, requests, _) = await ClientAsync();
        await using var _ = fixture;
        using var body = JsonDocument.Parse("""{"note":"x","agent_id":"a"}""");

        var ex = await Assert.ThrowsAsync<ToolInputException>(() =>
            Raw(new ApiPolicyOptions { ReadOnly = true }).InvokeAsync(client, "/agents/notes/", "POST", body.RootElement, null, null, CancellationToken.None));

        Assert.Contains("read-only", ex.Message, StringComparison.Ordinal);
        Assert.Empty(requests);
    }

    [Fact]
    public void Operator_denials_apply_to_typed_tools_too() {
        var policy = new ApiPolicy(new ApiPolicyOptions { Deny = ["POST /agents/*/cmd"] });

        Assert.Contains("TRMM_API_DENY", policy.OperatorDenial("POST", "/agents/abc/cmd"), StringComparison.Ordinal);
        Assert.Null(policy.OperatorDenial("POST", "/agents/abc/reboot"));
        Assert.Contains("read-only", new ApiPolicy(new ApiPolicyOptions { ReadOnly = true }).OperatorDenial("POST", "/agents/abc/reboot"), StringComparison.Ordinal);
    }
}
