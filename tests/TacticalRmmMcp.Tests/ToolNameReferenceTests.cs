using System.ComponentModel;
using System.Reflection;
using System.Text.RegularExpressions;
using TacticalRmmMcp.Modules.Channel;
using TacticalRmmMcp.Modules.Common.Models;
using TacticalRmmMcp.Modules.Mcp;
using Xunit;

namespace TacticalRmmMcp.Tests;

public partial class ToolNameReferenceTests {
    private const BindingFlags Members =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    [GeneratedRegex("trmm_[a-z_]+")]
    private static partial Regex ToolToken();

    private static IEnumerable<(string Source, string Text)> Descriptions() =>
        typeof(TacticalRmmMcpTools).Assembly.GetTypes().SelectMany(type =>
            Described(type.FullName!, type)
                .Concat(type.GetMembers(Members).SelectMany(member =>
                    Described($"{type.Name}.{member.Name}", member)
                        .Concat((member as MethodBase)?.GetParameters()
                            .SelectMany(p => Described($"{type.Name}.{member.Name}({p.Name})", p)) ?? []))));

    private static IEnumerable<(string Source, string Text)> Described(string source, ICustomAttributeProvider target) =>
        target.GetCustomAttributes(typeof(DescriptionAttribute), false)
            .Cast<DescriptionAttribute>()
            .Select(d => (source, d.Description));

    private static IEnumerable<(string Source, string Text)> Instructions() {
        var config = new AppConfig {
            AuthBaseUrl = "http://localhost:3000",
            PublicBaseUrl = "http://localhost:3000",
            TacticalRmm = new TacticalRmmSettings { Url = "https://api.example.com" }
        };
        bool[] flags = [true, false];
        var session =
            from mode in Enum.GetValues<McpHostMode>()
            from authenticated in flags
            from readOnly in flags
            select ($"instructions {mode} auth={authenticated} ro={readOnly}",
                McpSessionInstructions.Build(config, authenticated, mode, readOnly));
        var prompts =
            from readOnly in flags
            from item in new (string Name, string Text)[] {
                ("prompt triage_alerts", TacticalRmmMcpPrompts.BuildTriageAlertsPrompt("error", "Acme", readOnly)),
                ("prompt triage_inbox", TacticalRmmMcpPrompts.BuildTriageInboxPrompt("alert", 10, readOnly)),
                ("prompt agent_health_check", TacticalRmmMcpPrompts.BuildAgentHealthCheckPrompt("abc")),
                ("prompt client_health_check", TacticalRmmMcpPrompts.BuildClientHealthCheckPrompt(10)),
                ("prompt troubleshoot actions", TacticalRmmMcpPrompts.BuildTroubleshootPrompt("abc", "disk full", actionsAvailable: true)),
                ("prompt troubleshoot no actions", TacticalRmmMcpPrompts.BuildTroubleshootPrompt("abc", "disk full", actionsAvailable: false))
            }
            select ($"{item.Name} ro={readOnly}", item.Text);
        return session
            .Concat(prompts)
            .Append(("channel instructions", ChannelNotifications.Instructions))
            .Append(("channel notice", ChannelNotifications.UntrustedNotice))
            .Append(("auth required", TacticalRmmMcpConstants.AuthRequiredMessage(config)));
    }

    [Fact]
    public void Descriptions_and_instructions_only_name_registered_tools() {
        var sources = Descriptions().Concat(Instructions()).ToList();

        var unknown = sources
            .SelectMany(s => ToolToken().Matches(s.Text).Select(m => (s.Source, Name: m.Value.TrimEnd('_'))))
            .Where(t => !McpToolsets.Tools.ContainsKey(t.Name))
            .Select(t => $"{t.Source}: {t.Name}")
            .Distinct()
            .ToList();

        Assert.Contains(sources, s => s.Text.Contains("trmm_list_agents", StringComparison.Ordinal));
        Assert.Empty(unknown);
    }
}
