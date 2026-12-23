using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using TacticalRmmMcp.Modules.TacticalRmm.Services;

namespace TacticalRmmMcp.Modules.Mcp;

/// <summary>A request that Tactical RMM answers with 403 exactly when the user's role lacks a tool's permission.</summary>
internal sealed record PermissionProbe(string Method, string Path);

/// <summary>
/// Finds the tools a user's Tactical RMM role doesn't allow, so tools/list can leave them out. Tactical RMM still
/// enforces the role on every call: a check that gets no clear answer leaves the tool listed.
/// </summary>
internal sealed partial class McpRolePermissions(bool enabled, ILogger<McpRolePermissions> logger) : IDisposable {
    internal const string HideDeniedToolsEnv = "MCP_HIDE_DENIED_TOOLS";

    // Tactical RMM checks the role before it looks an agent up, and its routes need an id of more than 20 characters.
    internal const string NoSuchAgent = "tacticalrmm-mcp-permission-check";

    private const int MaxParallelProbes = 8;
    private static readonly TimeSpan ProbeDeadline = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CompleteLifetime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan PartialLifetime = TimeSpan.FromSeconds(30);

    /// <summary>OPTIONS never runs an action. The GETs name a record that doesn't exist, for routes whose read permission only a GET shows.</summary>
    internal static readonly IReadOnlyDictionary<string, PermissionProbe> Probes = BuildProbes();

    private readonly MemoryCache _denied = new(new MemoryCacheOptions());

    internal static McpRolePermissions Create(IConfiguration configuration, ILogger<McpRolePermissions> logger) =>
        new(configuration[HideDeniedToolsEnv]?.Trim().ToLowerInvariant() switch {
            null or "" or "1" or "true" or "yes" or "on" => true,
            "0" or "false" or "no" or "off" => false,
            var other => throw new InvalidOperationException($"{HideDeniedToolsEnv} must be true or false, not '{other}'.")
        }, logger);

    /// <summary>The tools among <paramref name="tools"/> that the client's user may not use.</summary>
    internal async Task<IReadOnlySet<string>> DeniedAsync(
        TacticalRmmClient? client, IEnumerable<string> tools, CancellationToken cancellationToken) {
        if (!enabled || client is null) {
            return new HashSet<string>();
        }
        var probed = tools.Where(Probes.ContainsKey).ToList();
        var key = client.SessionId ?? "";
        if (!_denied.TryGetValue(key, out IReadOnlySet<PermissionProbe>? denied) || denied is null) {
            (denied, var complete) = await ProbeAsync(client, probed.Select(t => Probes[t]).Distinct(), cancellationToken).ConfigureAwait(false);
            _denied.Set(key, denied, complete ? CompleteLifetime : PartialLifetime);
        }
        return probed.Where(t => denied.Contains(Probes[t])).ToHashSet(StringComparer.Ordinal);
    }

    private async Task<(IReadOnlySet<PermissionProbe> Denied, bool Complete)> ProbeAsync(
        TacticalRmmClient client, IEnumerable<PermissionProbe> probes, CancellationToken cancellationToken) {
        var denied = new ConcurrentBag<PermissionProbe>();
        var unanswered = 0;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(ProbeDeadline);
        try {
            await Parallel.ForEachAsync(
                probes,
                new ParallelOptions { MaxDegreeOfParallelism = MaxParallelProbes, CancellationToken = deadline.Token },
                async (probe, ct) => {
                    try {
                        var response = await client.SendRawAsync(new HttpMethod(probe.Method), probe.Path, null, null, ct).ConfigureAwait(false);
                        if (IsRoleDenial(response)) {
                            denied.Add(probe);
                        } else if (response.Status is 403 or 429 or >= 500) {
                            Interlocked.Increment(ref unanswered);
                        }
                    } catch (HttpRequestException) {
                        Interlocked.Increment(ref unanswered);
                    }
                }).ConfigureAwait(false);
        } catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) {
            unanswered++;
        } catch (UnauthorizedAccessException) {
            unanswered++;
        }
        if (unanswered > 0) {
            RolePermissionsIncomplete(logger);
        }
        return (denied.ToHashSet(), unanswered == 0);
    }

    // A proxy in front of Tactical RMM may refuse OPTIONS with a 403 of its own, which says nothing about the role.
    private static bool IsRoleDenial(TacticalRmmRawResponse response) {
        if (response.Status != 403) {
            return false;
        }
        try {
            using var doc = JsonDocument.Parse(response.Body);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("detail", out _);
        } catch (JsonException) {
            return false;
        }
    }

    private static Dictionary<string, PermissionProbe> BuildProbes() {
        var probes = new Dictionary<string, PermissionProbe>(StringComparer.Ordinal);
        void Add(string method, string path, params string[] tools) {
            var probe = new PermissionProbe(method, path);
            foreach (var tool in tools) {
                probes["trmm_" + tool] = probe;
            }
        }

        Add("GET", $"/agents/{NoSuchAgent}/", "list_agents", "get_agent", "fleet_summary");
        Add("GET", $"/agents/{NoSuchAgent}/checks/", "list_agent_checks", "get_check_history");
        Add("GET", $"/agents/{NoSuchAgent}/tasks/", "list_agent_tasks");
        Add("GET", $"/agents/{NoSuchAgent}/notes/", "list_agent_notes");
        Add("GET", $"/agents/{NoSuchAgent}/pendingactions/", "list_pending_actions");
        Add("GET", $"/software/{NoSuchAgent}/", "list_agent_software");
        Add("GET", "/clients/0/", "list_clients", "get_client");
        Add("GET", "/clients/sites/0/", "list_sites");
        Add("GET", "/alerts/0/", "list_alerts", "get_alert");
        Add("GET", "/scripts/0/", "list_scripts", "get_script");
        Add("OPTIONS", "/agents/v2/history/", "get_agent_history", "list_script_history");
        Add("OPTIONS", $"/agents/{NoSuchAgent}/eventlog/Application/1/", "get_event_log");
        Add("OPTIONS", $"/agents/{NoSuchAgent}/processes/", "list_agent_processes");
        Add("OPTIONS", $"/services/{NoSuchAgent}/", "list_agent_services", "service_action");
        Add("OPTIONS", $"/winupdate/{NoSuchAgent}/", "list_agent_updates", "scan_updates", "install_updates");
        Add("OPTIONS", "/logs/audit/", "list_audit_logs");
        Add("OPTIONS", "/agents/notes/", "add_agent_note");
        Add("OPTIONS", "/agents/maintenance/bulk/", "set_maintenance_mode");
        Add("OPTIONS", "/alerts/bulk/", "update_alert");
        Add("OPTIONS", $"/agents/{NoSuchAgent}/cmd/", "run_command");
        Add("OPTIONS", $"/agents/{NoSuchAgent}/runscript/", "run_script");
        Add("OPTIONS", $"/agents/{NoSuchAgent}/reboot/", "reboot_agent");
        Add("OPTIONS", $"/agents/{NoSuchAgent}/recover/", "recover_agent");
        Add("OPTIONS", $"/checks/{NoSuchAgent}/run/", "run_checks");
        Add("OPTIONS", "/tasks/0/run/", "run_task");
        return probes;
    }

    [LoggerMessage(EventId = 1600, Level = LogLevel.Warning, Message = "Some Tactical RMM role checks got no clear answer, so the tool list may include tools the user can't use")]
    private static partial void RolePermissionsIncomplete(ILogger logger);

    public void Dispose() => _denied.Dispose();
}
