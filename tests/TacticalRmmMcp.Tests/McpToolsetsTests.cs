using System.Reflection;
using System.Text;
using Microsoft.Extensions.Configuration;
using ModelContextProtocol.Server;
using TacticalRmmMcp.Modules.Mcp;
using Xunit;

namespace TacticalRmmMcp.Tests;

public class McpToolsetsTests {
    internal static readonly string[] RemovedTools = ["trmm_setup", "trmm_setup_cache_webhook", "trmm_query", "trmm_list_tickets"];

    private static McpToolsets Parse(string? toolsets = null, string? enabled = null) =>
        McpToolsets.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            [McpToolsets.ToolsetsEnv] = toolsets,
            [McpToolsets.EnabledToolsEnv] = enabled
        }).Build());

    internal static IEnumerable<(MethodInfo Method, string Name, McpServerToolAttribute Tool)> ToolMethods() =>
        typeof(TacticalRmmMcpTools).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Select(m => (Method: m, Tool: m.GetCustomAttribute<McpServerToolAttribute>()))
            .Where(t => t.Tool is not null)
            .Select(t => (t.Method, t.Tool!.Name ?? SnakeCase(t.Method.Name), t.Tool!));

    private static string SnakeCase(string name) {
        var sb = new StringBuilder();
        foreach (var c in name) {
            if (char.IsUpper(c) && sb.Length > 0) {
                sb.Append('_');
            }
            sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    [Fact]
    public void Every_tool_has_a_toolset_and_every_toolset_entry_is_a_tool() {
        var tools = ToolMethods().Select(t => t.Name).ToHashSet();

        Assert.DoesNotContain(tools, t => !McpToolsets.Tools.ContainsKey(t));
        Assert.DoesNotContain(McpToolsets.Tools.Keys, t => !tools.Contains(t));
        Assert.DoesNotContain(RemovedTools, tools.Contains);
    }

    [Fact]
    public void Write_tools_are_annotated_as_writes_and_reads_as_read_only() {
        var tools = ToolMethods().ToList();

        Assert.All(tools.Where(t => McpToolsets.IsWrite(t.Name)), t => Assert.False(t.Tool.ReadOnly, t.Name));
        Assert.All(tools.Where(t => t.Tool.ReadOnly), t => Assert.False(McpToolsets.IsWrite(t.Name), t.Name));
        var writesToTacticalRmm = tools.Where(t => !t.Tool.ReadOnly && t.Tool.OpenWorld).Select(t => t.Name).ToHashSet();
        Assert.Equal(
            writesToTacticalRmm.Except(["trmm_api_invoke", "trmm_sign_out"]).Order(StringComparer.Ordinal),
            McpToolsets.Tools.Where(t => t.Value.Writes).Select(t => t.Key).Order(StringComparer.Ordinal));
        Assert.False(McpToolsets.IsWrite("trmm_sign_out"));
        Assert.True(tools.Single(t => t.Name == "trmm_run_command").Tool.Destructive);
        Assert.True(tools.Single(t => t.Name == "trmm_reboot_agent").Tool.Destructive);
        Assert.False(tools.Single(t => t.Name == "trmm_add_agent_note").Tool.Destructive);
    }

    [Fact]
    public void Defaults_leave_out_actions() {
        var toolsets = Parse();

        Assert.Equal(McpToolsets.Defaults.Order(StringComparer.Ordinal), toolsets.EnabledToolsets.Order(StringComparer.Ordinal));
        Assert.True(toolsets.IsAllowed("trmm_list_agents"));
        Assert.True(toolsets.IsAllowed("trmm_list_alerts"));
        Assert.True(toolsets.IsAllowed("trmm_api_get"));
        Assert.False(toolsets.IsAllowed("trmm_run_command"));
        Assert.False(toolsets.IsAllowed("trmm_reboot_agent"));
        Assert.False(toolsets.IsAllowed("trmm_setup"));
    }

    [Fact]
    public void Events_join_the_defaults_only_with_the_webhook_receiver() {
        static McpToolsets WithReceiver(string? toolsets) =>
            McpToolsets.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
                [McpToolsets.ToolsetsEnv] = toolsets
            }).Build(), webhookReceiver: true);

        Assert.False(Parse().IsAllowed("trmm_events_list"));
        Assert.True(Parse("default,events").IsAllowed("trmm_events_claim"));
        Assert.True(WithReceiver(null).IsAllowed("trmm_events_list"));
        Assert.True(WithReceiver("default").IsAllowed("trmm_events_complete"));
        Assert.False(WithReceiver("core").IsAllowed("trmm_events_list"));
        Assert.False(McpToolsets.IsWrite("trmm_events_claim"));
        Assert.False(McpToolsets.IsWrite("trmm_events_complete"));
    }

    [Theory]
    [InlineData("default,actions", "trmm_run_script", true)]
    [InlineData("default,actions", "trmm_list_agents", true)]
    [InlineData("actions", "trmm_list_agents", false)]
    [InlineData(" Agents , CORE ", "trmm_auth_status", true)]
    [InlineData(" Agents , CORE ", "trmm_list_alerts", false)]
    [InlineData("all", "trmm_install_updates", true)]
    public void Opt_in_toolsets_add_their_tools(string toolsets, string tool, bool allowed) =>
        Assert.Equal(allowed, Parse(toolsets).IsAllowed(tool));

    [Fact]
    public void An_unknown_toolset_fails() {
        var ex = Assert.Throws<InvalidOperationException>(() => Parse("core,invoices"));

        Assert.Contains("Unknown toolset 'invoices'", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Enabled_tools_narrow_the_enabled_toolsets() {
        var toolsets = Parse(enabled: "trmm_list_agents, GetAgent, auth_status");

        Assert.True(toolsets.IsAllowed("trmm_list_agents"));
        Assert.True(toolsets.IsAllowed("trmm_get_agent"));
        Assert.True(toolsets.IsAllowed("trmm_auth_status"));
        Assert.False(toolsets.IsAllowed("trmm_add_agent_note"));
    }

    [Fact]
    public void Enabled_tools_must_exist_and_be_in_an_enabled_toolset() {
        var removed = Assert.Throws<InvalidOperationException>(() => Parse(enabled: "trmm_list_tickets"));
        var optIn = Assert.Throws<InvalidOperationException>(() => Parse(enabled: "trmm_run_command"));

        Assert.Contains("isn't a tool", removed.Message, StringComparison.Ordinal);
        Assert.Contains("actions", optIn.Message, StringComparison.Ordinal);
        Assert.True(Parse("default,actions", "trmm_run_command").IsAllowed("trmm_run_command"));
    }
}
