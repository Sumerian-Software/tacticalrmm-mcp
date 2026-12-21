using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using TacticalRmmMcp.Modules.TacticalRmm.Catalog;
using TacticalRmmMcp.Modules.TacticalRmm.RawApi;

namespace TacticalRmmMcp.Modules.Mcp;

/// <summary>What a tool call changes when it is not a read.</summary>
internal enum McpToolTarget {
    TacticalRmm,
    Server,
    External
}

internal sealed record McpToolRiskInfo(ApiRiskTier Tier, McpToolTarget Target);

/// <summary>Adds the call's risk tier, what it changes and whether it was only a preview to a tool result's <c>_meta</c>.</summary>
internal static class McpToolRisk {
    internal const string MetaKey = "tacticalrmm/risk";

    private const string TriggerFireTool = "trmm_trigger_fire";

    /// <summary>Every tool that is not read-only, and the read-only tools that are not plain reads.</summary>
    internal static readonly IReadOnlyDictionary<string, McpToolRiskInfo> Tools = BuildTools();

    private static Dictionary<string, McpToolRiskInfo> BuildTools() {
        var tools = new Dictionary<string, McpToolRiskInfo>(StringComparer.Ordinal);
        void Add(ApiRiskTier tier, McpToolTarget target, params string[] names) {
            foreach (var name in names) {
                tools["trmm_" + name] = new McpToolRiskInfo(tier, target);
            }
        }

        Add(ApiRiskTier.ReadSensitive, McpToolTarget.TacticalRmm, "list_audit_logs");
        Add(ApiRiskTier.Write, McpToolTarget.TacticalRmm, "add_agent_note", "set_maintenance_mode", "update_alert", "sign_out");
        Add(ApiRiskTier.SideEffect, McpToolTarget.TacticalRmm, "run_checks", "run_task", "service_action", "scan_updates", "recover_agent");
        Add(ApiRiskTier.Destructive, McpToolTarget.TacticalRmm, "run_command", "run_script", "reboot_agent", "install_updates", "api_invoke", "proposal_approve");
        Add(ApiRiskTier.SideEffect, McpToolTarget.External, "trigger_fire");
        Add(ApiRiskTier.Write, McpToolTarget.Server, "clear_cache", "events_claim", "events_complete", "proposal_create", "proposal_reject");
        return tools;
    }

    internal static void Annotate(CallToolResult result, Tool tool, IDictionary<string, JsonElement>? arguments) {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(tool);
        var readOnly = tool.Annotations?.ReadOnlyHint ?? false;
        var risk = new JsonObject {
            ["tier"] = ApiTiers.Name(Tier(result, tool.Name, readOnly, arguments)),
            ["read_only"] = readOnly,
            ["destructive"] = !readOnly && (tool.Annotations?.DestructiveHint ?? true)
        };
        if (Info(tool.Name, readOnly) is { Tier: not (ApiRiskTier.Read or ApiRiskTier.ReadSensitive) } info) {
            risk["changes"] = info.Target switch {
                McpToolTarget.Server => "server",
                McpToolTarget.External => "external",
                _ => "tacticalrmm"
            };
        }
        if (IsPreview(result, tool.Name, arguments)) {
            risk["preview"] = true;
        }
        result.Meta ??= [];
        result.Meta[MetaKey] = risk;
    }

    internal static ApiRiskTier Tier(CallToolResult result, string tool, bool readOnly, IDictionary<string, JsonElement>? arguments) {
        if (tool is ApiRawAccess.GetTool or ApiRawAccess.InvokeTool && Reported(result) is { } reported
            && ApiTiers.Parse(reported.Tier) is { } tier) {
            return tier;
        }
        var info = Info(tool, readOnly) ?? new McpToolRiskInfo(ApiRiskTier.Destructive, McpToolTarget.TacticalRmm);
        return info.Tier;
    }

    private static McpToolRiskInfo? Info(string tool, bool readOnly) =>
        Tools.TryGetValue(tool, out var info) ? info
        : readOnly ? new McpToolRiskInfo(ApiRiskTier.Read, McpToolTarget.TacticalRmm)
        : null;

    private static bool IsPreview(CallToolResult result, string tool, IDictionary<string, JsonElement>? arguments) => tool switch {
        TriggerFireTool => Flag(arguments, "dry_run", true),
        ApiRawAccess.InvokeTool => Reported(result)?.DryRun == true,
        _ => false
    };

    private static bool Flag(IDictionary<string, JsonElement>? arguments, string name, bool fallback) {
        if (arguments is null || !arguments.TryGetValue(name, out var value)) {
            return fallback;
        }
        return value.ValueKind switch {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(value.GetString(), out var parsed) => parsed,
            _ => fallback
        };
    }

    private static (string? Tier, bool DryRun)? Reported(CallToolResult result) {
        if (result.Content.FirstOrDefault() is not TextContentBlock { Text: { } text }) {
            return null;
        }
        try {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) {
                return null;
            }
            var tier = root.TryGetProperty("tier", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            var dryRun = root.TryGetProperty("dry_run", out var d) && d.ValueKind == JsonValueKind.True;
            return (tier, dryRun);
        } catch (JsonException) {
            return null;
        }
    }
}
