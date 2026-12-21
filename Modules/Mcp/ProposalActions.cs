using System.Text.Json;
using System.Text.Json.Nodes;
using TacticalRmmMcp.Modules.TacticalRmm.Services;

namespace TacticalRmmMcp.Modules.Mcp;

/// <summary>
/// The typed writes a proposal can hold, and how each one's arguments become a <see cref="WritePlan"/>. Creating and approving a
/// proposal both go through here, so stored arguments are validated again when someone approves.
/// </summary>
internal static class ProposalActions {
    private sealed record Spec(string[] Arguments, Func<Args, McpToolLimits?, WritePlan> Plan);

    private static readonly Dictionary<string, Spec> Specs = new(StringComparer.Ordinal) {
        ["trmm_run_command"] = new(["agent_id", "command", "shell", "timeout", "custom_shell", "run_as_user"], (a, limits) =>
            TacticalRmmMcpTools.RunCommandPlan(a.Str("agent_id"), a.Str("command"), a.Str("shell"), a.Int("timeout") ?? 30,
                a.OptStr("custom_shell"), a.Bool("run_as_user") ?? false, limits)),
        ["trmm_run_script"] = new(["agent_id", "script_id", "args", "env_vars", "timeout", "run_as_user"], (a, limits) =>
            TacticalRmmMcpTools.RunScriptPlan(a.Str("agent_id"), a.Int("script_id") ?? 0, a.Strings("args"), a.Strings("env_vars"),
                a.Int("timeout") ?? 90, a.Bool("run_as_user") ?? false, limits)),
        ["trmm_reboot_agent"] = new(["agent_id", "at"], (a, _) => TacticalRmmMcpTools.RebootPlan(a.Str("agent_id"), a.OptStr("at"))),
        ["trmm_run_checks"] = new(["agent_id"], (a, _) => TacticalRmmMcpTools.RunChecksPlan(a.Str("agent_id"))),
        ["trmm_run_task"] = new(["task_id", "agent_id"], (a, _) => TacticalRmmMcpTools.RunTaskPlan(a.Int("task_id") ?? 0, a.OptStr("agent_id"))),
        ["trmm_service_action"] = new(["agent_id", "service", "action"], (a, _) =>
            TacticalRmmMcpTools.ServiceActionPlan(a.Str("agent_id"), a.Str("service"), a.Str("action"))),
        ["trmm_scan_updates"] = new(["agent_id"], (a, _) => TacticalRmmMcpTools.ScanUpdatesPlan(a.Str("agent_id"))),
        ["trmm_install_updates"] = new(["agent_id"], (a, _) => TacticalRmmMcpTools.InstallUpdatesPlan(a.Str("agent_id"))),
        ["trmm_recover_agent"] = new(["agent_id", "mode"], (a, _) => TacticalRmmMcpTools.RecoverPlan(a.Str("agent_id"), a.Str("mode"))),
        ["trmm_set_maintenance_mode"] = new(["enabled", "agent_id", "site_id", "client_id"], (a, _) =>
            TacticalRmmMcpTools.MaintenanceModePlan(a.Bool("enabled") ?? throw new ToolInputException("arguments.enabled is required"),
                a.OptStr("agent_id"), a.Int("site_id"), a.Int("client_id"))),
        ["trmm_update_alert"] = new(["ids", "action", "snooze_days"], (a, _) =>
            TacticalRmmMcpTools.UpdateAlertPlan(a.Ints("ids"), a.Str("action"), a.Int("snooze_days"))),
        ["trmm_add_agent_note"] = new(["agent_id", "note"], (a, _) => TacticalRmmMcpTools.AddAgentNotePlan(a.Str("agent_id"), a.Str("note")))
    };

    internal static IReadOnlyCollection<string> Tools => Specs.Keys;

    /// <summary>Validates <paramref name="arguments"/> for <paramref name="tool"/>; returns the plan and the canonical arguments.</summary>
    internal static (WritePlan Plan, string Canonical) Build(string tool, JsonElement arguments, McpToolLimits? limits) {
        var name = McpToolsets.NormalizeName(tool?.Trim() ?? "");
        if (!Specs.TryGetValue(name, out var spec)) {
            throw new ToolInputException($"tool must be one of {string.Join(", ", Specs.Keys)}");
        }
        if (arguments.ValueKind != JsonValueKind.Object) {
            throw new ToolInputException("arguments must be an object with the tool's arguments");
        }
        var unknown = arguments.EnumerateObject().Select(p => p.Name).Where(n => !spec.Arguments.Contains(n, StringComparer.Ordinal)).ToList();
        if (unknown.Count > 0) {
            throw new ToolInputException($"{name} doesn't take {string.Join(", ", unknown)}; its arguments are {string.Join(", ", spec.Arguments)}");
        }
        var canonical = new JsonObject();
        foreach (var argument in spec.Arguments) {
            if (arguments.TryGetProperty(argument, out var value) && value.ValueKind != JsonValueKind.Null) {
                canonical[argument] = JsonNode.Parse(value.GetRawText());
            }
        }
        return (spec.Plan(new Args(name, arguments), limits), canonical.ToJsonString());
    }

    /// <summary>Rebuilds the plan from stored canonical arguments.</summary>
    internal static WritePlan Rebuild(string tool, string canonical, McpToolLimits? limits) =>
        Build(tool, JsonElement.Parse(canonical), limits).Plan;

    private sealed class Args(string tool, JsonElement values) {
        private JsonElement? Get(string name) =>
            values.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;

        private ToolInputException Wrong(string name, string kind) => new($"{tool}: arguments.{name} must be {kind}");

        public string Str(string name) => OptStr(name) ?? throw new ToolInputException($"{tool}: arguments.{name} is required");

        public string? OptStr(string name) => Get(name) switch {
            null => null,
            { ValueKind: JsonValueKind.String } v => v.GetString(),
            _ => throw Wrong(name, "a string")
        };

        public int? Int(string name) => Get(name) switch {
            null => null,
            { ValueKind: JsonValueKind.Number } v when v.TryGetInt32(out var n) => n,
            _ => throw Wrong(name, "an integer")
        };

        public bool? Bool(string name) => Get(name) switch {
            null => null,
            { ValueKind: JsonValueKind.True } => true,
            { ValueKind: JsonValueKind.False } => false,
            _ => throw Wrong(name, "true or false")
        };

        public string[]? Strings(string name) => Get(name) switch {
            null => null,
            { ValueKind: JsonValueKind.Array } v when v.EnumerateArray().All(i => i.ValueKind == JsonValueKind.String) =>
                [.. v.EnumerateArray().Select(i => i.GetString()!)],
            _ => throw Wrong(name, "an array of strings")
        };

        public int[] Ints(string name) => Get(name) switch {
            { ValueKind: JsonValueKind.Array } v when v.EnumerateArray().All(i => i.ValueKind == JsonValueKind.Number && i.TryGetInt32(out _)) =>
                [.. v.EnumerateArray().Select(i => i.GetInt32())],
            _ => throw Wrong(name, "an array of integers")
        };
    }
}
