using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using TacticalRmmMcp.Modules.Mcp;
using Xunit;

namespace TacticalRmmMcp.Tests;

public sealed class McpToolRiskTests {
    private static CallToolResult Result(string text = "{}") => new() { Content = [new TextContentBlock { Text = text }] };

    private static Tool Tool(string name, bool readOnly, bool destructive = false) =>
        new() { Name = name, Annotations = new ToolAnnotations { ReadOnlyHint = readOnly, DestructiveHint = destructive } };

    private static Dictionary<string, JsonElement>? Args(string? json) =>
        json is null ? null : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json);

    private static JsonElement Risk(CallToolResult result) =>
        JsonSerializer.SerializeToElement(result.Meta![McpToolRisk.MetaKey]);

    private static JsonElement Annotate(string tool, bool readOnly, string? arguments = null, string text = "{}", bool destructive = false) {
        var result = Result(text);
        McpToolRisk.Annotate(result, Tool(tool, readOnly, destructive), Args(arguments));
        return Risk(result);
    }

    private static IEnumerable<(string Name, bool ReadOnly)> RegisteredTools() =>
        typeof(McpToolsets).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance))
            .Select(m => (Method: m, Attribute: m.GetCustomAttribute<McpServerToolAttribute>()))
            .Where(x => x.Attribute is not null)
            .Select(x => (x.Attribute!.Name ?? Regex.Replace(x.Method.Name, "(?<!^)([A-Z])", "_$1").ToLowerInvariant(), x.Attribute.ReadOnly));

    [Fact]
    public void Every_tool_that_is_not_read_only_has_a_tier() {
        var tools = RegisteredTools().ToList();

        Assert.NotEmpty(tools);
        Assert.All(tools.Where(t => !t.ReadOnly), t => Assert.True(McpToolRisk.Tools.ContainsKey(t.Name), $"{t.Name} has no entry in McpToolRisk.Tools"));
        Assert.All(McpToolRisk.Tools.Keys, name => Assert.Contains(name, tools.Select(t => t.Name)));
    }

    [Fact]
    public void Plain_reads_are_read_and_change_nothing() {
        var risk = Annotate("trmm_get_agent", readOnly: true);

        Assert.Equal("read", risk.GetProperty("tier").GetString());
        Assert.True(risk.GetProperty("read_only").GetBoolean());
        Assert.False(risk.TryGetProperty("changes", out _));
        Assert.False(risk.TryGetProperty("preview", out _));
    }

    [Fact]
    public void The_audit_log_is_a_sensitive_read() {
        var risk = Annotate("trmm_list_audit_logs", readOnly: true);

        Assert.Equal("read-sensitive", risk.GetProperty("tier").GetString());
        Assert.False(risk.TryGetProperty("changes", out _));
    }

    [Theory]
    [InlineData("trmm_run_command", "destructive")]
    [InlineData("trmm_run_script", "destructive")]
    [InlineData("trmm_reboot_agent", "destructive")]
    [InlineData("trmm_install_updates", "destructive")]
    [InlineData("trmm_service_action", "side-effect")]
    [InlineData("trmm_run_checks", "side-effect")]
    [InlineData("trmm_update_alert", "write")]
    [InlineData("trmm_add_agent_note", "write")]
    public void Actions_on_endpoints_carry_their_tier(string tool, string tier) {
        var risk = Annotate(tool, readOnly: false, destructive: tier == "destructive");

        Assert.Equal(tier, risk.GetProperty("tier").GetString());
        Assert.Equal("tacticalrmm", risk.GetProperty("changes").GetString());
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("""{"dry_run":"false"}""", false)]
    public void Firing_a_trigger_is_an_external_side_effect(string? arguments, bool preview) {
        var risk = Annotate("trmm_trigger_fire", readOnly: false, arguments);

        Assert.Equal("side-effect", risk.GetProperty("tier").GetString());
        Assert.Equal("external", risk.GetProperty("changes").GetString());
        Assert.Equal(preview, risk.TryGetProperty("preview", out var p) && p.GetBoolean());
    }

    [Theory]
    [InlineData("trmm_clear_cache", false, "write")]
    [InlineData("trmm_events_claim", false, "write")]
    [InlineData("trmm_events_complete", false, "write")]
    public void Server_only_tools_say_so(string tool, bool destructive, string tier) {
        var risk = Annotate(tool, readOnly: false, destructive: destructive);

        Assert.Equal(tier, risk.GetProperty("tier").GetString());
        Assert.Equal("server", risk.GetProperty("changes").GetString());
    }

    [Theory]
    [InlineData("""{"executed":true,"operation":"POST /clients","tier":"write"}""", "write", false)]
    [InlineData("""{"dry_run":true,"operation":"DELETE /clients/{id}","tier":"destructive"}""", "destructive", true)]
    [InlineData("""{"executed":true,"operation":"POST /agents/{agent_id}/wol","tier":"side-effect"}""", "side-effect", false)]
    [InlineData("not json", "destructive", false)]
    public void Raw_api_calls_report_the_operation_tier(string text, string tier, bool preview) {
        var risk = Annotate("trmm_api_invoke", readOnly: false, text: text, destructive: true);

        Assert.Equal(tier, risk.GetProperty("tier").GetString());
        Assert.Equal("tacticalrmm", risk.GetProperty("changes").GetString());
        Assert.Equal(preview, risk.TryGetProperty("preview", out var p) && p.GetBoolean());
    }

    [Fact]
    public void Raw_reads_report_a_sensitive_tier() {
        var risk = Annotate("trmm_api_get", readOnly: true, text: """{"operation":"GET /core/keystore","tier":"read-sensitive"}""");

        Assert.Equal("read-sensitive", risk.GetProperty("tier").GetString());
    }

    [Fact]
    public void Other_tools_ignore_a_tier_in_their_text() {
        Assert.Equal("read", Annotate("trmm_api_search", readOnly: true, text: """{"tier":"destructive"}""").GetProperty("tier").GetString());
    }

    [Fact]
    public void An_unknown_write_tool_is_treated_as_destructive() {
        Assert.Equal("destructive", Annotate("trmm_new_thing", readOnly: false).GetProperty("tier").GetString());
    }
}
