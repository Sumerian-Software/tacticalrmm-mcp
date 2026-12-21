using System.Text;

namespace TacticalRmmMcp.Modules.Mcp;

internal sealed record McpToolInfo(IReadOnlyList<string> Toolsets, bool Writes);

/// <summary>The toolset each MCP tool belongs to, and which tools a deployment exposes.</summary>
internal sealed class McpToolsets {
    internal const string ToolsetsEnv = "MCP_TOOLSETS";
    internal const string EnabledToolsEnv = "MCP_ENABLED_TOOLS";

    internal const string Core = "core";
    internal const string Api = "api";
    internal const string Agents = "agents";
    internal const string Clients = "clients";
    internal const string Alerts = "alerts";
    internal const string Scripts = "scripts";
    internal const string Logs = "logs";
    internal const string Actions = "actions";
    internal const string Events = "events";
    internal const string Triggers = "triggers";
    internal const string Proposals = "proposals";

    internal static readonly string[] Defaults = [Core, Api, Agents, Clients, Alerts, Scripts, Logs];
    internal static readonly string[] OptIn = [Actions, Events, Triggers, Proposals];
    internal static readonly string[] All = [.. Defaults, .. OptIn];

    internal static readonly IReadOnlyDictionary<string, McpToolInfo> Tools = BuildTools();

    private readonly HashSet<string> _toolsets;
    private readonly HashSet<string>? _enabledTools;

    private McpToolsets(HashSet<string> toolsets, HashSet<string>? enabledTools) {
        _toolsets = toolsets;
        _enabledTools = enabledTools;
    }

    public IReadOnlySet<string> EnabledToolsets => _toolsets;

    public bool IsAllowed(string toolName) =>
        Tools.TryGetValue(toolName, out var info)
        && info.Toolsets.Any(_toolsets.Contains)
        && (_enabledTools is null || _enabledTools.Contains(toolName));

    internal static bool IsWrite(string toolName) => Tools.TryGetValue(toolName, out var info) && info.Writes;

    /// <summary>The default toolsets; <see cref="Events"/> and <see cref="Triggers"/> join automatically when configured.
    /// <see cref="Actions"/> (commands, scripts, reboots) is only ever on when MCP_TOOLSETS names it.</summary>
    internal static string[] DefaultsFor(bool webhookReceiver, bool triggers = false) =>
        [.. Defaults,
            .. webhookReceiver ? [Events] : Array.Empty<string>(),
            .. triggers ? [Triggers] : Array.Empty<string>()];

    internal static McpToolsets FromConfiguration(IConfiguration configuration, bool webhookReceiver = false, bool triggers = false) {
        ArgumentNullException.ThrowIfNull(configuration);
        var toolsets = ParseToolsets(configuration[ToolsetsEnv], DefaultsFor(webhookReceiver, triggers));
        var enabled = ParseEnabledTools(configuration[EnabledToolsEnv], toolsets);
        return new McpToolsets(toolsets, enabled);
    }

    private static HashSet<string> ParseToolsets(string? raw, string[] defaults) {
        var names = (raw ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (names.Length == 0) {
            return [.. defaults];
        }
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in names.Select(n => n.ToLowerInvariant())) {
            switch (name) {
                case "all":
                    result.UnionWith(All);
                    break;
                case "default":
                    result.UnionWith(defaults);
                    break;
                default:
                    if (!All.Contains(name, StringComparer.Ordinal)) {
                        throw new InvalidOperationException(
                            $"Unknown toolset '{name}' in {ToolsetsEnv}. Toolsets: {string.Join(", ", All)}; " +
                            "\"default\" adds the default ones and \"all\" every one.");
                    }
                    result.Add(name);
                    break;
            }
        }
        return result;
    }

    private static HashSet<string>? ParseEnabledTools(string? raw, HashSet<string> toolsets) {
        var names = (raw ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (names.Length == 0) {
            return null;
        }
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in names.Select(NormalizeName)) {
            if (!Tools.TryGetValue(name, out var info)) {
                throw new InvalidOperationException(
                    $"{EnabledToolsEnv} names '{name}', which isn't a tool on this server. " +
                    "See the CHANGELOG for renamed and removed tools.");
            }
            if (!info.Toolsets.Any(toolsets.Contains)) {
                throw new InvalidOperationException(
                    $"{EnabledToolsEnv} names '{name}' from the {string.Join("/", info.Toolsets)} toolset, " +
                    $"which {ToolsetsEnv} doesn't enable.");
            }
            result.Add(name);
        }
        return result;
    }

    internal static string NormalizeName(string name) {
        if (name.StartsWith("trmm_", StringComparison.OrdinalIgnoreCase)) {
            return name.ToLowerInvariant();
        }
        if (name.StartsWith("Trmm", StringComparison.Ordinal)) {
            return ToSnakeCase(name);
        }
        return "trmm_" + ToSnakeCase(name);
    }

    private static string ToSnakeCase(string name) {
        var sb = new StringBuilder(name.Length + 8);
        for (var i = 0; i < name.Length; i++) {
            var c = name[i];
            if (char.IsUpper(c) && i > 0) {
                sb.Append('_');
            }
            sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    private static Dictionary<string, McpToolInfo> BuildTools() {
        var tools = new Dictionary<string, McpToolInfo>(StringComparer.Ordinal);
        void Add(string toolset, bool writes, params string[] names) {
            foreach (var name in names) {
                tools["trmm_" + name] = new McpToolInfo([toolset], writes);
            }
        }

        Add(Core, false, "auth_status", "whoami", "sign_out", "clear_cache");
        Add(Api, false, "api_search", "api_describe", "api_get", "api_invoke");
        Add(Agents, false, "list_agents", "get_agent", "get_agent_history", "list_agent_checks", "list_agent_tasks",
            "list_agent_software", "list_agent_updates", "list_agent_services", "list_agent_notes", "list_pending_actions",
            "get_check_history", "get_event_log", "list_agent_processes", "fleet_summary");
        Add(Agents, true, "add_agent_note", "set_maintenance_mode");
        Add(Clients, false, "list_clients", "get_client", "list_sites");
        Add(Alerts, false, "list_alerts", "get_alert");
        Add(Alerts, true, "update_alert");
        Add(Scripts, false, "list_scripts", "get_script", "list_script_history");
        Add(Logs, false, "list_audit_logs");
        Add(Actions, true, "run_command", "run_script", "reboot_agent", "run_checks", "run_task", "service_action",
            "scan_updates", "install_updates", "recover_agent");
        Add(Events, false, "events_list", "events_claim", "events_complete");
        Add(Triggers, false, "triggers_list");
        Add(Triggers, true, "trigger_fire");
        Add(Proposals, false, "proposal_list", "proposal_create", "proposal_reject");
        Add(Proposals, true, "proposal_approve");
        return tools;
    }
}
