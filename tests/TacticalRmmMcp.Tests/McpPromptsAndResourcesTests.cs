using Microsoft.Extensions.Configuration;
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
    [InlineData("trmm://tickets/5", "all", false)]
    public void Resource_uris_follow_their_toolsets(string resource, string? toolsets, bool allowed) =>
        Assert.Equal(allowed, TacticalRmmMcpResources.IsUriAllowed(resource, Toolsets(toolsets)));

    [Fact]
    public void Resource_uris_escape_agent_ids() {
        Assert.Equal("trmm://agents/a%2Fb", TacticalRmmMcpResources.AgentUri("a/b"));
        Assert.Equal("trmm://alerts/7", TacticalRmmMcpResources.AlertUri(7));
    }

    [Fact]
    public void Completion_matches_by_substring() {
        var result = McpCompletions.Match(["error", "warning", "info"], "war");

        Assert.Equal(["warning"], result.Completion.Values);
    }
}
