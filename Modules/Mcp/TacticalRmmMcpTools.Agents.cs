using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using TacticalRmmMcp.Modules.Common.Models;
using TacticalRmmMcp.Modules.TacticalRmm.Caching;
using TacticalRmmMcp.Modules.TacticalRmm.Endpoints;
using TacticalRmmMcp.Modules.TacticalRmm.RawApi;
using TacticalRmmMcp.Modules.TacticalRmm.Services;

namespace TacticalRmmMcp.Modules.Mcp;

internal partial class TacticalRmmMcpTools {
    internal const int DefaultListLimit = 100;
    internal const int MaxListLimit = 1000;

    internal static readonly string[] AgentSummaryFields = [
        "agent_id", "hostname", "client_name", "site_name", "monitoring_type", "description", "status", "plat",
        "operating_system", "last_seen", "boot_time", "needs_reboot", "maintenance_mode", "logged_username",
        "pending_actions_count", "has_patches_pending", "checks", "version"
    ];

    internal static readonly string[] AgentDetailFields = [
        "agent_id", "hostname", "client_name", "site_name", "client", "site", "monitoring_type", "description", "status",
        "plat", "goarch", "operating_system", "public_ip", "local_ips", "last_seen", "boot_time", "needs_reboot",
        "maintenance_mode", "logged_in_username", "last_logged_in_user", "cpu_model", "total_ram", "disks", "graphics",
        "make_model", "physical_disks", "serial_number", "version", "timezone", "time_zone", "custom_fields", "checks",
        "alert_template", "policy", "block_policy_inheritance", "patches_last_installed", "overdue_email_alert",
        "overdue_text_alert", "overdue_dashboard_alert", "offline_time", "overdue_time", "check_interval", "winupdatepolicy",
        "applied_policies", "effective_patch_policy"
    ];

    private static readonly string[] CheckSummaryFields = [
        "id", "check_type", "readable_desc", "name", "check_result", "alert_severity", "fails_b4_alert", "policy",
        "run_interval", "assigned_tasks", "email_alert", "text_alert", "dashboard_alert"
    ];

    private static readonly string[] TaskSummaryFields = [
        "id", "name", "task_type", "enabled", "policy", "actions", "task_result", "schedule", "run_time_date",
        "alert_severity", "collector_all_output", "custom_field", "continue_on_error"
    ];

    private static readonly string[] SoftwareFields = ["name", "version", "publisher", "install_date"];
    private static readonly string[] SoftwareDetailFields = ["name", "version", "publisher", "install_date", "size", "uninstall"];

    private static readonly string[] UpdateFields = [
        "id", "kb", "title", "severity", "installed", "downloaded", "action", "result", "date_installed", "categories"
    ];
    private static readonly string[] UpdateDetailFields = [.. UpdateFields, "description"];

    private static readonly string[] ServiceFields = ["name", "display_name", "status", "start_type"];
    private static readonly string[] ServiceDetailFields = ["name", "display_name", "status", "start_type", "pid", "username", "description", "binpath"];
    private static readonly string[] HistoryFields = ["id", "time", "type", "username", "command", "results", "script_results", "script"];
    private const int HistoryPreviewChars = 150;

    private static readonly string[] ClientSummaryFields = ["id", "name", "sites", "agent_count", "failing_checks", "alert_template", "block_policy_inheritance"];

    private static readonly string[] SiteSummaryFields = ["id", "name", "client", "client_name", "agent_count", "failing_checks", "alert_template"];

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List Tactical RMM agents (endpoints) the signed-in user can see, optionally for one client or site, with status, OS, " +
                 "last seen, reboot and patch flags and a failing-checks summary. Filter with the parameters rather than pulling every agent.")]
    public static Task<string> TrmmListAgents(
        TacticalRmmClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Optional client id")] int? client_id = null,
        [Description("Optional site id (takes precedence over client_id)")] int? site_id = null,
        [Description("Optional monitoring type: server or workstation")] string? monitoring_type = null,
        [Description("Optional status: online, offline or overdue")] string? status = null,
        [Description("Optional case-insensitive substring of hostname or description")] string? search = null,
        [Description("Only agents that need a reboot")] bool? needs_reboot = null,
        [Description("Max agents to return (1-1000, default 100)")] int limit = DefaultListLimit,
        CancellationToken cancellationToken = default) {
        var max = Limit(limit);
        var query = new Dictionary<string, string>(StringComparer.Ordinal);
        if (site_id is { } site) {
            query["site"] = Positive(site, "site_id").ToString(CultureInfo.InvariantCulture);
        } else if (client_id is { } client) {
            query["client"] = Positive(client, "client_id").ToString(CultureInfo.InvariantCulture);
        }
        if (Blank(monitoring_type)?.ToLowerInvariant() is { } type) {
            query["monitoring_type"] = type is "server" or "workstation" ? type : throw new ToolInputException("monitoring_type must be server or workstation");
        }
        var statusFilter = Blank(status)?.ToLowerInvariant();
        if (statusFilter is not (null or "online" or "offline" or "overdue")) {
            throw new ToolInputException("status must be online, offline or overdue");
        }
        var needle = Blank(search);
        return WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var data = await client.CachedAsync(TacticalRmmCacheTier.List, "GET /agents/ summary",
                TacticalRmmReadCache.CanonicalQuery(query), [TacticalRmmCacheTags.Agents],
                async ct => TrimFields(await client.GetAsync<JsonElement>("/agents/", query, ct).ConfigureAwait(false), AgentSummaryFields),
                cancellationToken).ConfigureAwait(false);
            var rows = Rows(data)
                .Where(a => statusFilter is null || string.Equals(Str(a, "status"), statusFilter, StringComparison.OrdinalIgnoreCase))
                .Where(a => needle is null || Contains(Str(a, "hostname"), needle) || Contains(Str(a, "description"), needle))
                .Where(a => needs_reboot is null || Bool(a, "needs_reboot") == needs_reboot)
                .ToList();
            return RenderRows("agents", [.. rows.Take(max)], AgentSummaryFields, total: rows.Count);
        }, cancellationToken);
    }

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Get one Tactical RMM agent by agent_id: hardware, OS, IPs, disks, logged-in user, custom fields, policy and patch settings.")]
    public static Task<string> TrmmGetAgent(
        TacticalRmmClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Agent id from trmm_list_agents")] string agent_id,
        CancellationToken cancellationToken = default) {
        var id = AgentId(agent_id);
        return WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var data = await client.GetCachedAsync<JsonElement>(TacticalRmmCacheTier.Entity, $"/agents/{id}/", null,
                [TacticalRmmCacheTags.Agent(id)], cancellationToken).ConfigureAwait(false);
            return RenderData(data, AgentDetailFields);
        }, cancellationToken);
    }

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Recent history of an agent: commands and scripts run (by whom, with results), newest first. " +
                 "Commands and output are cut to a 150-character preview unless full=true.")]
    public static Task<string> TrmmGetAgentHistory(
        TacticalRmmClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Agent id")] string agent_id,
        [Description("Entries to return (1-200, default 25)")] int limit = 25,
        [Description("Return commands and output in full instead of a 150-character preview")] bool full = false,
        CancellationToken cancellationToken = default) {
        var id = AgentId(agent_id);
        var size = limit is >= 1 and <= 200 ? limit : throw new ToolInputException("limit must be 1-200");
        return WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var data = await client.GetAsync<JsonElement>($"/agents/v2/{id}/history/",
                new Dictionary<string, string> { ["page"] = "1", ["page_size"] = size.ToString(CultureInfo.InvariantCulture) },
                cancellationToken).ConfigureAwait(false);
            var total = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("count", out var c) && c.TryGetInt32(out var n) ? n : (int?)null;
            var rows = Rows(data).Take(size).Select(r => full ? r : HistoryPreview(r)).ToList();
            return RenderRows("history", rows, full ? null : HistoryFields, total: total);
        }, cancellationToken);
    }

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List an agent's checks with their latest result (status, output, last run). The id here is the check id; " +
                 "check_result.id is what trmm_get_check_history takes.")]
    public static Task<string> TrmmListAgentChecks(
        TacticalRmmClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Agent id")] string agent_id,
        [Description("Only checks whose latest result is failing")] bool failing_only = false,
        CancellationToken cancellationToken = default) {
        var id = AgentId(agent_id);
        return WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var data = await client.GetCachedAsync<JsonElement>(TacticalRmmCacheTier.Entity, $"/agents/{id}/checks/", null,
                [TacticalRmmCacheTags.Agent(id), TacticalRmmCacheTags.Checks], cancellationToken).ConfigureAwait(false);
            var rows = Rows(data)
                .Where(c => !failing_only || (c.TryGetProperty("check_result", out var r) && Str(r, "status") == "failing"))
                .ToList();
            return RenderRows("checks", rows, CheckSummaryFields);
        }, cancellationToken);
    }

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("A check's result history (one data point per run) for graphs and trends. Takes the check result id from trmm_list_agent_checks (check_result.id).")]
    public static Task<string> TrmmGetCheckHistory(
        TacticalRmmClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Check result id (check_result.id)")] int check_result_id,
        [Description("Days of history (1-90, default 1)")] int days = 1,
        CancellationToken cancellationToken = default) {
        var resultId = Positive(check_result_id, "check_result_id");
        var window = days is >= 1 and <= 90 ? days : throw new ToolInputException("days must be 1-90");
        return WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var data = await client.PatchAsync<JsonElement>($"/checks/{resultId}/history/", new { timeFilter = window },
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return RenderRows("history", Rows(data), null);
        }, cancellationToken);
    }

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List an agent's automated tasks with their last run result.")]
    public static Task<string> TrmmListAgentTasks(
        TacticalRmmClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Agent id")] string agent_id,
        CancellationToken cancellationToken = default) {
        var id = AgentId(agent_id);
        return WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var data = await client.GetCachedAsync<JsonElement>(TacticalRmmCacheTier.Entity, $"/agents/{id}/tasks/", null,
                [TacticalRmmCacheTags.Agent(id), TacticalRmmCacheTags.Tasks], cancellationToken).ConfigureAwait(false);
            return RenderRows("tasks", Rows(data), TaskSummaryFields);
        }, cancellationToken);
    }

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List software installed on an agent (as last collected by the agent), optionally filtered by name.")]
    public static Task<string> TrmmListAgentSoftware(
        TacticalRmmClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Agent id")] string agent_id,
        [Description("Optional case-insensitive substring of the software name or publisher")] string? search = null,
        [Description("Include size and uninstall command")] bool detail = false,
        CancellationToken cancellationToken = default) {
        var id = AgentId(agent_id);
        var needle = Blank(search);
        return WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var data = await client.GetCachedAsync<JsonElement>(TacticalRmmCacheTier.Entity, $"/software/{id}/", null,
                [TacticalRmmCacheTags.Agent(id)], cancellationToken).ConfigureAwait(false);
            var software = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("software", out var list) ? list : data;
            var rows = Rows(software)
                .Where(s => needle is null || Contains(Str(s, "name"), needle) || Contains(Str(s, "publisher"), needle))
                .ToList();
            return RenderRows("software", rows, detail ? SoftwareDetailFields : SoftwareFields);
        }, cancellationToken);
    }

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List Windows updates Tactical RMM knows for an agent, with install state and approval action.")]
    public static Task<string> TrmmListAgentUpdates(
        TacticalRmmClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Agent id")] string agent_id,
        [Description("Only updates that are not installed yet")] bool pending_only = true,
        [Description("Include each update's description")] bool detail = false,
        CancellationToken cancellationToken = default) {
        var id = AgentId(agent_id);
        return WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var data = await client.GetCachedAsync<JsonElement>(TacticalRmmCacheTier.Entity, $"/winupdate/{id}/", null,
                [TacticalRmmCacheTags.Agent(id)], cancellationToken).ConfigureAwait(false);
            var updates = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("winupdates", out var list) ? list : data;
            var rows = Rows(updates).Where(u => !pending_only || Bool(u, "installed") != true).ToList();
            return RenderRows("updates", rows, detail ? UpdateDetailFields : UpdateFields);
        }, cancellationToken);
    }

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List Windows services on an agent, read live (it must be online). " +
                 "attention=true shows only automatic services that aren't running; some (e.g. sppsvc, edgeupdate) stop by design. detail=true adds description, path, account and pid.")]
    public static Task<string> TrmmListAgentServices(
        TacticalRmmClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Agent id")] string agent_id,
        [Description("Optional case-insensitive substring of the service or display name")] string? search = null,
        [Description("Optional status filter, e.g. running or stopped")] string? status = null,
        [Description("Only automatic-start services that aren't running")] bool attention = false,
        [Description("Include description, binary path, account and pid")] bool detail = false,
        CancellationToken cancellationToken = default) {
        var id = AgentId(agent_id);
        var needle = Blank(search);
        var state = Blank(status);
        return WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var data = await client.GetAsync<JsonElement>($"/services/{id}/", cancellationToken: cancellationToken).ConfigureAwait(false);
            var rows = Rows(data)
                .Where(s => needle is null || Contains(Str(s, "name"), needle) || Contains(Str(s, "display_name"), needle))
                .Where(s => state is null || string.Equals(Str(s, "status"), state, StringComparison.OrdinalIgnoreCase))
                .Where(s => !attention || (Str(s, "start_type")?.StartsWith("Automatic", StringComparison.OrdinalIgnoreCase) == true
                    && !string.Equals(Str(s, "status"), "running", StringComparison.OrdinalIgnoreCase)))
                .ToList();
            return RenderRows("services", rows, detail ? ServiceDetailFields : ServiceFields);
        }, cancellationToken);
    }

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List notes on an agent (newest first), or every note the user can see when agent_id is omitted.")]
    public static Task<string> TrmmListAgentNotes(
        TacticalRmmClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Optional agent id")] string? agent_id = null,
        CancellationToken cancellationToken = default) {
        var path = Blank(agent_id) is { } raw ? $"/agents/{AgentId(raw)}/notes/" : "/agents/notes/";
        return WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var data = await client.GetAsync<JsonElement>(path, cancellationToken: cancellationToken).ConfigureAwait(false);
            var notes = Rows(data).OrderByDescending(n => Str(n, "entry_time"), StringComparer.Ordinal).ToList();
            return RenderRows("notes", notes, null);
        }, cancellationToken);
    }

    [McpServerTool(ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Description("Add a note to an agent (visible to technicians in Tactical RMM).")]
    public static Task<string> TrmmAddAgentNote(
        TacticalRmmClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        ApiPolicy policy,
        [Description("Agent id")] string agent_id,
        [Description("Note text")] string note,
        CancellationToken cancellationToken = default) {
        RequireWritable(policy);
        var plan = AddAgentNotePlan(agent_id, note);
        if (policy.OperatorDenial(plan.Method, plan.Path) is { } denial) {
            throw new ToolInputException($"not allowed: {denial}");
        }
        return WithClient(clientFactory, httpContextAccessor, appConfig, client => plan.Execute!(client, cancellationToken), cancellationToken);
    }

    internal static WritePlan AddAgentNotePlan(string agent_id, string note) {
        var id = AgentId(agent_id);
        var text = Blank(note) ?? throw new ToolInputException("note is required");
        return new WritePlan("POST", "/agents/notes/", id, $"add a note to agent {id}: {McpInteractions.Clip(text)}") {
            Execute = async (client, ct) => {
                var result = await client.PostAsync<JsonElement>("/agents/notes/", new { agent_id = id, note = text }, cancellationToken: ct)
                    .ConfigureAwait(false);
                return ToJson(new { success = true, agent_id = id, message = Message(result) ?? "Note added." });
            }
        };
    }

    [McpServerTool(ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("Turn maintenance mode on or off for one agent, or for every agent of a site or client. Agents in maintenance mode raise no alerts. " +
                 "read_back in the result lists any agents that didn't change.")]
    public static Task<string> TrmmSetMaintenanceMode(
        TacticalRmmClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        ApiPolicy policy,
        [Description("true to enable maintenance mode, false to disable it")] bool enabled,
        [Description("One agent id")] string? agent_id = null,
        [Description("A site id (all its agents)")] int? site_id = null,
        [Description("A client id (all its agents)")] int? client_id = null,
        ApiConfirmationTokens? tokens = null,
        RequestContext<CallToolRequestParams>? context = null,
        CancellationToken cancellationToken = default) {
        RequireWritable(policy);
        var plan = MaintenanceModePlan(enabled, agent_id, site_id, client_id);
        return WithClient(clientFactory, httpContextAccessor, appConfig, async client =>
            await TypedWriteRefusalAsync(policy, context, tokens, client, plan, ask: plan.AgentId is null, cancellationToken)
                .ConfigureAwait(false) ?? await plan.Execute!(client, cancellationToken).ConfigureAwait(false), cancellationToken);
    }

    internal static WritePlan MaintenanceModePlan(bool enabled, string? agent_id, int? site_id, int? client_id) {
        var targets = (Blank(agent_id) is null ? 0 : 1) + (site_id is null ? 0 : 1) + (client_id is null ? 0 : 1);
        if (targets != 1) {
            throw new ToolInputException("pass exactly one of agent_id, site_id or client_id");
        }
        var mode = enabled ? "on" : "off";
        if (Blank(agent_id) is { } raw) {
            var id = AgentId(raw);
            return new WritePlan("PUT", $"/agents/{id}/", id, $"turn maintenance mode {mode} for agent {id}") {
                Execute = async (client, ct) => {
                    var result = await client.PutAsync<JsonElement>($"/agents/{id}/", new { maintenance_mode = enabled }, cancellationToken: ct)
                        .ConfigureAwait(false);
                    await client.InvalidateCacheAsync([TacticalRmmCacheTags.Agent(id), TacticalRmmCacheTags.Agents], ct).ConfigureAwait(false);
                    var readBack = await WriteReadBack.MaintenanceModeAsync(client, enabled, id, null, null, ct).ConfigureAwait(false);
                    return ToJson(new { success = true, maintenance_mode = enabled, message = Message(result), read_back = readBack });
                }
            };
        }
        var (type, targetId) = site_id is { } s ? ("Site", Positive(s, "site_id")) : ("Client", Positive(client_id!.Value, "client_id"));
        return new WritePlan("POST", "/agents/maintenance/bulk/", null,
            $"turn maintenance mode {mode} for every agent of {type.ToLowerInvariant()} {targetId.ToString(CultureInfo.InvariantCulture)}") {
            Execute = async (client, ct) => {
                var result = await client.PostAsync<JsonElement>("/agents/maintenance/bulk/", new { type, id = targetId, action = enabled }, cancellationToken: ct)
                    .ConfigureAwait(false);
                await client.InvalidateCacheAsync([TacticalRmmCacheTags.Resource(TacticalRmmCacheTags.AgentsArea)], ct).ConfigureAwait(false);
                var readBack = await WriteReadBack.MaintenanceModeAsync(client, enabled, null, site_id, client_id, ct).ConfigureAwait(false);
                return ToJson(new { success = true, maintenance_mode = enabled, message = Message(result), read_back = readBack });
            }
        };
    }

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List pending actions (scheduled reboots, software installs, patch runs queued for offline agents) for an agent, or all of them.")]
    public static Task<string> TrmmListPendingActions(
        TacticalRmmClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Optional agent id")] string? agent_id = null,
        CancellationToken cancellationToken = default) {
        var path = Blank(agent_id) is { } raw ? $"/agents/{AgentId(raw)}/pendingactions/" : "/logs/pendingactions/";
        return WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var data = await client.GetAsync<JsonElement>(path, cancellationToken: cancellationToken).ConfigureAwait(false);
            return RenderRows("pending_actions", Rows(data), null);
        }, cancellationToken);
    }

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List Tactical RMM clients (customers) with their sites, agent counts and failing-check counts.")]
    public static Task<string> TrmmListClients(
        TacticalRmmClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Optional case-insensitive substring of the client name")] string? search = null,
        CancellationToken cancellationToken = default) {
        var needle = Blank(search);
        return WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var data = await client.GetCachedAsync<JsonElement>(TacticalRmmCacheTier.List, "/clients/", null,
                [TacticalRmmCacheTags.Clients], cancellationToken).ConfigureAwait(false);
            var rows = Rows(data).Where(c => needle is null || Contains(Str(c, "name"), needle)).ToList();
            return RenderRows("clients", rows, ClientSummaryFields);
        }, cancellationToken);
    }

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Get one Tactical RMM client by id, with its sites and custom fields.")]
    public static Task<string> TrmmGetClient(
        TacticalRmmClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Client id")] int client_id,
        CancellationToken cancellationToken = default) {
        var id = Positive(client_id, "client_id");
        return WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var data = await client.GetCachedAsync<JsonElement>(TacticalRmmCacheTier.Entity, $"/clients/{id}/", null,
                [TacticalRmmCacheTags.Client(id)], cancellationToken).ConfigureAwait(false);
            return RenderData(data);
        }, cancellationToken);
    }

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List Tactical RMM sites, optionally for one client.")]
    public static Task<string> TrmmListSites(
        TacticalRmmClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Optional client id")] int? client_id = null,
        CancellationToken cancellationToken = default) =>
        WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var data = await client.GetCachedAsync<JsonElement>(TacticalRmmCacheTier.List, "/clients/sites/", null,
                [TacticalRmmCacheTags.Clients], cancellationToken).ConfigureAwait(false);
            var rows = Rows(data).Where(s => client_id is null || Int(s, "client") == client_id).ToList();
            return RenderRows("sites", rows, SiteSummaryFields);
        }, cancellationToken);

    internal const string AgentIdHint =
        "agent_id must be a Tactical RMM agent id (the long id from trmm_list_agents), not a hostname";

    // Tactical RMM routes agent ids with the pattern [^/]{20}[^/]+, so anything shorter is a hostname or a typo.
    internal static string AgentId(string? raw) =>
        TacticalRmmWebhookEvents.AgentId(JsonSerializer.SerializeToElement(raw?.Trim())) is { Length: > 20 } id
            ? id
            : throw new ToolInputException(AgentIdHint);

    internal static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static int Positive(int value, string name) =>
        value > 0 ? value : throw new ToolInputException($"{name} must be a positive integer");

    private static int Limit(int limit) =>
        limit is >= 1 and <= MaxListLimit ? limit : throw new ToolInputException($"limit must be 1-{MaxListLimit}");

    private static void RequireWritable(ApiPolicy policy) {
        if (policy.Options.ReadOnly) {
            throw new ToolInputException($"the server is read-only ({ApiPolicyOptions.ReadOnlyEnv}=true)");
        }
    }

    internal static List<JsonElement> Rows(JsonElement data) => data.ValueKind switch {
        JsonValueKind.Array => [.. data.EnumerateArray()],
        JsonValueKind.Object when data.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array =>
            [.. results.EnumerateArray()],
        JsonValueKind.Object => [data],
        _ => []
    };

    private static int? Int(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;

    private static bool Contains(string? haystack, string needle) =>
        haystack is not null && haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);

    private static string? Message(JsonElement result) => result.ValueKind == JsonValueKind.String ? result.GetString() : null;


    private static JsonElement HistoryPreview(JsonElement entry) {
        if (JsonSerializer.SerializeToNode(entry) is not System.Text.Json.Nodes.JsonObject node) {
            return entry;
        }
        foreach (var key in new[] { "command", "results" }) {
            if (node[key] is { } value && value.GetValueKind() == JsonValueKind.String) {
                node[key] = Preview(value.GetValue<string>());
            }
        }
        if (node["script_results"] is System.Text.Json.Nodes.JsonObject script) {
            foreach (var key in new[] { "stdout", "stderr" }) {
                if (script[key] is { } value && value.GetValueKind() == JsonValueKind.String) {
                    script[key] = Preview(value.GetValue<string>());
                }
            }
        }
        return JsonSerializer.SerializeToElement(node);
    }

    private static string Preview(string text) {
        var flat = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return flat.Length <= HistoryPreviewChars ? flat : flat[..HistoryPreviewChars] + "… (full=true for all)";
    }

    /// <summary>
    /// The operator's deny/allow rules for a typed write, then the user's confirmation when <paramref name="ask"/>: null to go
    /// ahead, or the reply to return instead.
    /// </summary>
    internal static async Task<string?> TypedWriteRefusalAsync(
        ApiPolicy policy, RequestContext<CallToolRequestParams>? context, ApiConfirmationTokens? tokens, TacticalRmmClient client, WritePlan plan, bool ask,
        CancellationToken cancellationToken) {
        if (policy.OperatorDenial(plan.Method, plan.Path) is { } denial) {
            throw new ToolInputException($"not allowed: {denial}");
        }
        if (!ask) {
            return null;
        }
        // The summary can shorten a long list, so the approval is tied to the arguments themselves.
        var arguments = JsonSerializer.SerializeToNode(context?.Params?.Arguments?.OrderBy(a => a.Key, StringComparer.Ordinal).ToDictionary());
        var binding = ApiConfirmationBinding.For(plan.Method, plan.Path, arguments, client.SessionId);
        var summary = plan.Summary;
        var outcome = await AskAsync(context, tokens, binding, $"Tactical RMM: {summary}?", cancellationToken).ConfigureAwait(false);
        return outcome switch {
            ElicitationOutcome.Confirmed => null,
            ElicitationOutcome.Declined => ToJson(new { dry_run = true, action = summary, next_step = "The user declined. Nothing changed." }),
            ElicitationOutcome.Failed => ToJson(new { dry_run = true, action = summary, next_step = PromptFailed }),
            _ when policy.Options.RequireHumanConfirmation => ToJson(new { dry_run = true, action = summary, next_step = NoHumanConfirmation }),
            _ => null
        };
    }

    private static readonly Dictionary<string, string> AgentIdsQuery = new() { ["detail"] = "false" };
    private static readonly string[] AgentIdField = ["agent_id"];

    /// <summary>Agent ids the signed-in Tactical RMM user can see, or null when nobody is signed in.</summary>
    internal static async Task<HashSet<string>?> VisibleAgentsAsync(
        TacticalRmmClientFactory clientFactory, IHttpContextAccessor? httpContextAccessor, CancellationToken cancellationToken) {
        var client = await clientFactory.CreateClientAsync(GetContext(httpContextAccessor), cancellationToken).ConfigureAwait(false);
        if (client is null) {
            return null;
        }
        using var hidden = TacticalRmmCacheObservation.Begin();
        var data = await client.CachedAsync(TacticalRmmCacheTier.List, "GET /agents/ ids", TacticalRmmReadCache.CanonicalQuery(AgentIdsQuery),
            [TacticalRmmCacheTags.Agents],
            async ct => TrimFields(await client.GetAsync<JsonElement>("/agents/", AgentIdsQuery, ct).ConfigureAwait(false), AgentIdField),
            cancellationToken).ConfigureAwait(false);
        return [.. Rows(data).Select(a => Str(a, "agent_id")).OfType<string>()];
    }
}
