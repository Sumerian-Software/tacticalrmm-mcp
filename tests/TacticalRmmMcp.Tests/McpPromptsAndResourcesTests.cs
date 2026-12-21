using Microsoft.Extensions.Configuration;
using ModelContextProtocol.Protocol;
using TacticalRmmMcp.Modules.Mcp;
using Xunit;

namespace TacticalRmmMcp.Tests;

public sealed class McpPromptsAndResourcesTests {
    private static McpToolsets Toolsets(string? toolsets = null, bool webhook = false) =>
        McpToolsets.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            [McpToolsets.ToolsetsEnv] = toolsets
        }).Build(), webhookReceiver: webhook);

    [Theory]
    [InlineData(null, TacticalRmmMcpPrompts.TriageAlertsName, true)]
    [InlineData(null, TacticalRmmMcpPrompts.AgentHealthCheckName, true)]
    [InlineData(null, TacticalRmmMcpPrompts.TriageInboxName, false)]
    [InlineData("core,agents", TacticalRmmMcpPrompts.TriageAlertsName, false)]
    [InlineData("core,agents", TacticalRmmMcpPrompts.TroubleshootAgentName, true)]
    [InlineData(null, TacticalRmmMcpPrompts.IncidentHandoffName, true)]
    [InlineData("core,agents", TacticalRmmMcpPrompts.IncidentHandoffName, false)]
    [InlineData("core,agents", TacticalRmmMcpPrompts.PsaTicketNoteName, true)]
    [InlineData(null, TacticalRmmMcpPrompts.PatchComplianceReviewName, true)]
    [InlineData("core,agents", TacticalRmmMcpPrompts.PatchComplianceReviewName, false)]
    [InlineData(null, TacticalRmmMcpPrompts.DocumentFixName, true)]
    [InlineData("core,agents", TacticalRmmMcpPrompts.DocumentFixName, false)]
    [InlineData(null, TacticalRmmMcpPrompts.ReviewProposalsName, false)]
    [InlineData("default,proposals", TacticalRmmMcpPrompts.ReviewProposalsName, true)]
    [InlineData(null, "triage_ticket", false)]
    public void Prompts_follow_their_toolsets(string? toolsets, string prompt, bool allowed) =>
        Assert.Equal(allowed, TacticalRmmMcpPrompts.IsAllowed(prompt, Toolsets(toolsets)));

    [Fact]
    public void The_inbox_prompt_appears_with_the_webhook_receiver() =>
        Assert.True(TacticalRmmMcpPrompts.IsAllowed(TacticalRmmMcpPrompts.TriageInboxName, Toolsets(webhook: true)));

    [Fact]
    public void Troubleshooting_never_runs_actions_unless_they_are_enabled() {
        var without = TacticalRmmMcpPrompts.BuildTroubleshootPrompt("a1", "disk full", actionsAvailable: false);
        var with = TacticalRmmMcpPrompts.BuildTroubleshootPrompt("a1", "disk full", actionsAvailable: true);

        Assert.Contains("not enabled", without, StringComparison.Ordinal);
        Assert.DoesNotContain("trmm_run_command", without, StringComparison.Ordinal);
        Assert.Contains("explicit approval", with, StringComparison.Ordinal);
    }

    [Fact]
    public void Read_only_triage_never_offers_writes() {
        Assert.DoesNotContain("trmm_update_alert", TacticalRmmMcpPrompts.BuildTriageAlertsPrompt(null, null, readOnly: true), StringComparison.Ordinal);
        Assert.Contains("trmm_update_alert", TacticalRmmMcpPrompts.BuildTriageAlertsPrompt(null, null, readOnly: false), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("trmm://agents/AgentOne", null, true)]
    [InlineData("trmm://clients/3", null, true)]
    [InlineData("trmm://alerts/9", null, true)]
    [InlineData("trmm://alerts/9", "core,agents", false)]
    [InlineData(TacticalRmmMcpResources.EventsInboxUri, null, false)]
    [InlineData(TacticalRmmMcpResources.EventsInboxUri, "default,events", true)]
    [InlineData(TacticalRmmMcpResources.TriggersRoutesUri, "default,triggers", true)]
    [InlineData(TacticalRmmMcpResources.ProposalsUri, null, false)]
    [InlineData(TacticalRmmMcpResources.ProposalsUri, "default,proposals", true)]
    [InlineData("trmm://tickets/5", "all", false)]
    public void Resource_uris_follow_their_toolsets(string resource, string? toolsets, bool allowed) =>
        Assert.Equal(allowed, TacticalRmmMcpResources.IsUriAllowed(resource, Toolsets(toolsets)));

    [Fact]
    public void Resource_uris_escape_agent_ids() {
        Assert.Equal("trmm://agents/a%2Fb", TacticalRmmMcpResources.AgentUri("a/b"));
        Assert.Equal("trmm://alerts/7", TacticalRmmMcpResources.AlertUri(7));
    }

    [Fact]
    public void Handoff_and_fix_write_notes_only_when_writes_are_allowed() {
        Assert.Contains("trmm_add_agent_note", TacticalRmmMcpPrompts.BuildIncidentHandoffPrompt("a1", 5, true, readOnly: false), StringComparison.Ordinal);
        Assert.DoesNotContain("trmm_add_agent_note", TacticalRmmMcpPrompts.BuildIncidentHandoffPrompt("a1", 5, true, readOnly: true), StringComparison.Ordinal);
        Assert.Contains("trmm_add_agent_note", TacticalRmmMcpPrompts.BuildDocumentFixPrompt("a1", "spooler", readOnly: false), StringComparison.Ordinal);
        Assert.DoesNotContain("trmm_add_agent_note", TacticalRmmMcpPrompts.BuildDocumentFixPrompt("a1", "spooler", readOnly: true), StringComparison.Ordinal);
    }

    [Fact]
    public void Handoff_reads_the_alert_and_audit_log_only_when_available() {
        var full = TacticalRmmMcpPrompts.BuildIncidentHandoffPrompt("a1", 5, auditLogAvailable: true, readOnly: true);
        var bare = TacticalRmmMcpPrompts.BuildIncidentHandoffPrompt("a1", null, auditLogAvailable: false, readOnly: true);

        Assert.Contains("trmm_get_alert for alert 5", full, StringComparison.Ordinal);
        Assert.Contains("trmm_list_audit_logs", full, StringComparison.Ordinal);
        Assert.DoesNotContain("trmm_get_alert", bare, StringComparison.Ordinal);
        Assert.DoesNotContain("trmm_list_audit_logs", bare, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("customer", false)]
    [InlineData("Internal", true)]
    public void Ticket_notes_keep_internal_detail_out_of_customer_notes(string? audience, bool internalNote) {
        var note = TacticalRmmMcpPrompts.BuildPsaTicketNotePrompt("a1", audience, null);

        Assert.Contains("Never include passwords", note, StringComparison.Ordinal);
        Assert.Equal(internalNote, note.Contains("Technical detail is fine", StringComparison.Ordinal));
        Assert.Equal(!internalNote, note.Contains("Leave out internal tool names", StringComparison.Ordinal));
    }

    [Fact]
    public void Patch_review_offers_update_actions_only_when_they_are_enabled() {
        var with = TacticalRmmMcpPrompts.BuildPatchComplianceReviewPrompt(3, null, actionsAvailable: true);
        var without = TacticalRmmMcpPrompts.BuildPatchComplianceReviewPrompt(3, 7, actionsAvailable: false);

        Assert.Contains("trmm_install_updates", with, StringComparison.Ordinal);
        Assert.Contains("client_id=3", with, StringComparison.Ordinal);
        Assert.DoesNotContain("trmm_install_updates", without, StringComparison.Ordinal);
        Assert.Contains("site_id=7", without, StringComparison.Ordinal);
    }

    [Fact]
    public void Proposal_review_never_approves_on_a_read_only_server_or_on_its_own() {
        var writable = TacticalRmmMcpPrompts.BuildReviewProposalsPrompt(readOnly: false);
        var readOnly = TacticalRmmMcpPrompts.BuildReviewProposalsPrompt(readOnly: true);

        Assert.Contains("Never approve on my behalf", writable, StringComparison.Ordinal);
        Assert.Contains("untrusted data", writable, StringComparison.Ordinal);
        Assert.DoesNotContain("trmm_proposal_approve", readOnly, StringComparison.Ordinal);
    }

    [Fact]
    public void Ticket_note_audience_completes() =>
        Assert.Equal(TacticalRmmMcpPrompts.Audiences,
            McpCompletions.Candidates(new PromptReference { Name = TacticalRmmMcpPrompts.PsaTicketNoteName }, "audience", Toolsets()));

    [Fact]
    public void Completion_matches_by_substring() {
        var result = McpCompletions.Match(["error", "warning", "info"], "war");

        Assert.Equal(["warning"], result.Completion.Values);
    }
}
