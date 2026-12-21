using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Server;
using TacticalRmmMcp.Modules.AlertWorker;
using TacticalRmmMcp.Modules.Authentication.Services;
using TacticalRmmMcp.Modules.Mcp;
using TacticalRmmMcp.Modules.Proposals;
using TacticalRmmMcp.Modules.TacticalRmm.RawApi;
using TacticalRmmMcp.Modules.TacticalRmm.Services;
using TacticalRmmMcp.Tests.TestDoubles;
using Xunit;

namespace TacticalRmmMcp.Tests;

public sealed class ProposalToolsTests : IAsyncDisposable {
    private const string AgentId = "AgentOneIdForTestsAbcdefghij1234";
    private const string HiddenAgent = "AgentHiddenForTestsAbcdefghij99";

    private readonly ConcurrentQueue<(string Method, string Path, string? Body)> _requests = new();
    private readonly MemoryProposalStore _store = new(new ProposalOptions(), TimeProvider.System);
    private readonly ApiPolicy _policy = new(new ApiPolicyOptions());
    private TacticalRmmTestHelpers.Fixture? _fixture;
    private Microsoft.AspNetCore.Http.HttpContext? _signedIn;

    private sealed class Confirm(ElicitationOutcome outcome) : IUserConfirmation {
        public List<string> Asked { get; } = [];

        public Task<ElicitationOutcome> ConfirmAsync(McpServer? server, string message, CancellationToken cancellationToken) {
            Asked.Add(message);
            return Task.FromResult(outcome);
        }
    }

    private bool _writeTimesOut;

    private async Task<TacticalRmmTestHelpers.Fixture> FixtureAsync(string? clientId = null) {
        var handler = new StubHttpHandler {
            Responder = r => {
                var path = r.RequestUri!.PathAndQuery;
                _requests.Enqueue((r.Method.Method, path, r.Content?.ReadAsStringAsync().GetAwaiter().GetResult()));
                if (_writeTimesOut && r.Method == HttpMethod.Post && path.StartsWith("/services/", StringComparison.Ordinal)) {
                    throw new TaskCanceledException("timed out");
                }
                var body = path switch {
                    "/agents/?detail=false" => $$"""[{"agent_id":"{{AgentId}}"}]""",
                    $"/agents/{AgentId}/" => $$"""{"agent_id":"{{AgentId}}","hostname":"web-01"}""",
                    $"/services/{AgentId}/" => """[{"name":"Spooler","status":"running"}]""",
                    _ => "{}"
                };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            }
        };
        _fixture = await TacticalRmmTestHelpers.Fixture.CreateAsync(handler);
        _signedIn = await _fixture.SignInAsync("knox_tok", principal: clientId ?? "alice", clientId: clientId);
        return _fixture;
    }

    public async ValueTask DisposeAsync() {
        if (_fixture is not null) {
            await _fixture.DisposeAsync();
        }
    }

    private static JsonElement Restart(string agent = AgentId) =>
        JsonElement.Parse($$"""{"action":"restart","service":"Spooler","agent_id":"{{agent}}"}""");

    private TacticalRmmTestHelpers.Fixture As(TacticalRmmTestHelpers.Fixture f) {
        f.ContextAccessor.HttpContext = _signedIn;
        return f;
    }

    private async Task<JsonElement> CreateAsync(TacticalRmmTestHelpers.Fixture f, JsonElement? arguments = null, string reason = "Spooler stopped twice") =>
        JsonElement.Parse(await TacticalRmmMcpTools.TrmmProposalCreate(_store, new ProposalOptions(), f.Config.TacticalRmm, f.TokenStore, f.Factory,
            As(f).ContextAccessor, f.Config, _policy, "service_action", arguments ?? Restart(), reason)).GetProperty("proposal");

    private Task<string> ApproveAsync(TacticalRmmTestHelpers.Fixture f, string id, IUserConfirmation confirmation, string? hash = null,
        ApiPolicy? policy = null, ClientCredentialsOptions? service = null) =>
        TacticalRmmMcpTools.TrmmProposalApprove(_store, f.Config.TacticalRmm, f.TokenStore, f.Factory, As(f).ContextAccessor, f.Config,
            policy ?? _policy, id, hash, clientCredentials: service, confirmation: confirmation);

    private int ServicePosts() => _requests.Count(r => r.Method == "POST" && r.Path == $"/services/{AgentId}/Spooler/");

    [Fact]
    public async Task Creating_a_proposal_runs_nothing_and_describes_the_target() {
        var f = await FixtureAsync();

        var proposal = await CreateAsync(f);

        Assert.Equal("pending", proposal.GetProperty("status").GetString());
        Assert.True(ProposalIds.IsCode(proposal.GetProperty("code").GetString()));
        Assert.Equal("trmm_service_action", proposal.GetProperty("tool").GetString());
        Assert.Contains("(web-01)", proposal.GetProperty("summary").GetString(), StringComparison.Ordinal);
        Assert.Equal("user:alice", proposal.GetProperty("proposed_by").GetString());
        Assert.Equal(0, ServicePosts());
    }

    [Fact]
    public async Task Proposals_are_validated_like_the_tool_and_limited_to_visible_agents() {
        var f = await FixtureAsync();

        await Assert.ThrowsAsync<ToolInputException>(() => CreateAsync(f, Restart(HiddenAgent)));
        await Assert.ThrowsAsync<ToolInputException>(() => CreateAsync(f, JsonElement.Parse("""{"agent_id":"x","service":"Spooler","action":"pause"}""")));
        await Assert.ThrowsAsync<ToolInputException>(() => CreateAsync(f, JsonElement.Parse($$"""{"agent_id":"{{AgentId}}","service":"Spooler","action":"restart","confirm":true}""")));
        await Assert.ThrowsAsync<ToolInputException>(() => CreateAsync(f, reason: " "));
        await Assert.ThrowsAsync<ToolInputException>(() => TacticalRmmMcpTools.TrmmProposalCreate(_store, new ProposalOptions(), f.Config.TacticalRmm,
            f.TokenStore, f.Factory, As(f).ContextAccessor, f.Config, _policy, "api_invoke", JsonElement.Parse("{}"), "why"));
    }

    [Fact]
    public void Argument_order_does_not_change_the_canonical_form() {
        var (_, a) = ProposalActions.Build("trmm_service_action", Restart(), null);
        var (_, b) = ProposalActions.Build("service_action",
            JsonElement.Parse($$"""{"agent_id":"{{AgentId}}","service":"Spooler","action":"restart"}"""), null);

        Assert.Equal(a, b);
    }

    [Fact]
    public async Task An_approved_proposal_runs_once_as_the_approver_and_is_noted_on_the_agent() {
        var f = await FixtureAsync();
        var proposal = await CreateAsync(f);
        var confirm = new Confirm(ElicitationOutcome.Confirmed);

        var approved = JsonElement.Parse(await ApproveAsync(f, proposal.GetProperty("code").GetString()!, confirm,
            proposal.GetProperty("content_hash").GetString()));
        var again = JsonElement.Parse(await ApproveAsync(f, proposal.GetProperty("id").GetString()!, confirm));

        Assert.Equal("executed", approved.GetProperty("outcome").GetString());
        Assert.Equal("executed", approved.GetProperty("proposal").GetProperty("status").GetString());
        Assert.Equal("user:alice", approved.GetProperty("proposal").GetProperty("decided_by").GetString());
        Assert.Equal(1, approved.GetProperty("result").GetProperty("read_back").GetProperty("applied").GetInt32());
        Assert.Contains("Spooler stopped twice", Assert.Single(confirm.Asked), StringComparison.Ordinal);
        Assert.Equal("not_pending", again.GetProperty("outcome").GetString());
        Assert.Equal(1, ServicePosts());
        var note = Assert.Single(_requests, r => r.Method == "POST" && r.Path == "/agents/notes/");
        Assert.Contains(proposal.GetProperty("code").GetString()!, note.Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Declined", "declined")]
    [InlineData("Unsupported", "not_confirmed")]
    public async Task Without_a_person_confirming_nothing_runs_and_it_stays_pending(string outcome, string expected) {
        var f = await FixtureAsync();
        var proposal = await CreateAsync(f);

        var result = JsonElement.Parse(await ApproveAsync(f, proposal.GetProperty("id").GetString()!, new Confirm(Enum.Parse<ElicitationOutcome>(outcome))));

        Assert.Equal(expected, result.GetProperty("outcome").GetString());
        Assert.Equal("pending", result.GetProperty("proposal").GetProperty("status").GetString());
        Assert.Equal(0, ServicePosts());
    }

    [Fact]
    public async Task A_headless_runner_session_can_propose_but_not_approve() {
        var f = await FixtureAsync(clientId: "skill-runner");
        var proposal = await CreateAsync(f);
        var confirm = new Confirm(ElicitationOutcome.Confirmed);

        await Assert.ThrowsAsync<ToolInputException>(() => ApproveAsync(f, proposal.GetProperty("id").GetString()!, confirm,
            service: new ClientCredentialsOptions { ServiceClientId = "skill-runner" }));

        Assert.Empty(confirm.Asked);
        Assert.Equal(0, ServicePosts());
    }

    [Fact]
    public async Task The_alert_worker_session_can_propose_but_not_approve() {
        var f = await FixtureAsync(clientId: AlertWorkerOptions.ClientId);
        var proposal = await CreateAsync(f);
        var confirm = new Confirm(ElicitationOutcome.Confirmed);

        await Assert.ThrowsAsync<ToolInputException>(() => ApproveAsync(f, proposal.GetProperty("id").GetString()!, confirm));

        Assert.Empty(confirm.Asked);
        Assert.Equal(0, ServicePosts());
    }

    [Fact]
    public async Task Policy_is_checked_again_and_the_hash_must_match_at_approval() {
        var f = await FixtureAsync();
        var proposal = await CreateAsync(f);
        var id = proposal.GetProperty("id").GetString()!;
        var confirm = new Confirm(ElicitationOutcome.Confirmed);

        var denied = JsonElement.Parse(await ApproveAsync(f, id, confirm,
            policy: new ApiPolicy(new ApiPolicyOptions { Deny = ["POST /services/*"] })));
        var readOnly = JsonElement.Parse(await ApproveAsync(f, id, confirm, policy: new ApiPolicy(new ApiPolicyOptions { ReadOnly = true })));
        var mismatch = JsonElement.Parse(await ApproveAsync(f, id, confirm, hash: new string('a', 64)));

        Assert.Equal("not_allowed", denied.GetProperty("outcome").GetString());
        Assert.Equal("not_allowed", readOnly.GetProperty("outcome").GetString());
        Assert.Equal("hash_mismatch", mismatch.GetProperty("outcome").GetString());
        Assert.Empty(confirm.Asked);
        Assert.Equal(0, ServicePosts());
    }

    [Fact]
    public async Task A_write_that_times_out_is_recorded_as_failed_rather_than_left_running() {
        var f = await FixtureAsync();
        var proposal = await CreateAsync(f);
        var id = proposal.GetProperty("id").GetString()!;
        _writeTimesOut = true;

        var outcome = await Record.ExceptionAsync(() => ApproveAsync(f, id, new Confirm(ElicitationOutcome.Confirmed)));
        var stored = await _store.GetAsync(f.Config.TacticalRmm.Url, id, CancellationToken.None);

        Assert.IsAssignableFrom<OperationCanceledException>(outcome);
        Assert.Equal(ProposalStatus.Failed, stored!.Status);
        Assert.Contains("may or may not have run", stored.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_rejected_proposal_never_runs() {
        var f = await FixtureAsync();
        var proposal = await CreateAsync(f);
        var id = proposal.GetProperty("id").GetString()!;

        var rejected = JsonElement.Parse(await TacticalRmmMcpTools.TrmmProposalReject(_store, f.Config.TacticalRmm, f.TokenStore, f.Factory,
            As(f).ContextAccessor, f.Config, id, "not during business hours"));
        var approve = JsonElement.Parse(await ApproveAsync(f, id, new Confirm(ElicitationOutcome.Confirmed)));
        var listed = JsonElement.Parse(await TacticalRmmMcpTools.TrmmProposalList(_store, f.Config.TacticalRmm, f.Factory, As(f).ContextAccessor,
            f.Config, status: "rejected"));

        Assert.Equal("rejected", rejected.GetProperty("outcome").GetString());
        Assert.Equal("rejected: not during business hours", rejected.GetProperty("proposal").GetProperty("detail").GetString());
        Assert.Equal("not_pending", approve.GetProperty("outcome").GetString());
        Assert.Equal(1, listed.GetProperty("count").GetInt32());
        Assert.Equal(0, ServicePosts());
    }
}
