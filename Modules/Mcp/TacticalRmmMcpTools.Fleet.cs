using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using TacticalRmmMcp.Modules.Common.Models;
using TacticalRmmMcp.Modules.TacticalRmm.Caching;
using TacticalRmmMcp.Modules.TacticalRmm.Services;

namespace TacticalRmmMcp.Modules.Mcp;

internal partial class TacticalRmmMcpTools {
    internal const int FleetMaxCheckedAgents = 50;
    private const int FleetCheckParallelism = 6;
    private const int FleetExamples = 5;

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Fleet health in one call, per client and in total: agents online, offline and overdue, not seen for stale_days, needing a reboot, " +
                 "with patches pending, in maintenance mode, and with failing checks. With check_details (default), also groups the failing " +
                 "checks by type across the worst agents (up to 50), reporting progress as it reads them.")]
    public static Task<string> TrmmFleetSummary(
        TacticalRmmClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Optional client id")] int? client_id = null,
        [Description("Optional site id (takes precedence over client_id)")] int? site_id = null,
        [Description("Days without contact that count as stale (1-90, default 7)")] int stale_days = 7,
        [Description("Group failing checks by type; reads each affected agent's checks (default true)")] bool check_details = true,
        IProgress<ProgressNotificationValue>? progress = null,
        TimeProvider? clock = null,
        CancellationToken cancellationToken = default) {
        if (stale_days is < 1 or > 90) {
            throw new ToolInputException("stale_days must be 1-90");
        }
        var query = new Dictionary<string, string>(StringComparer.Ordinal);
        if (site_id is { } site) {
            query["site"] = Positive(site, "site_id").ToString(CultureInfo.InvariantCulture);
        } else if (client_id is { } clientId) {
            query["client"] = Positive(clientId, "client_id").ToString(CultureInfo.InvariantCulture);
        }
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        return WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            McpInteractions.ReportProgress(progress, 0, 1, "Listing agents...");
            var data = await client.CachedAsync(TacticalRmmCacheTier.List, "GET /agents/ summary",
                TacticalRmmReadCache.CanonicalQuery(query), [TacticalRmmCacheTags.Agents],
                async ct => TrimFields(await client.GetAsync<JsonElement>("/agents/", query, ct).ConfigureAwait(false), AgentSummaryFields),
                cancellationToken).ConfigureAwait(false);
            var agents = Rows(data).Where(a => a.ValueKind == JsonValueKind.Object).ToList();
            var staleBefore = now.AddDays(-stale_days);

            var byClient = agents
                .GroupBy(a => Str(a, "client_name") ?? "(no client)", StringComparer.Ordinal)
                .Select(g => (Name: g.Key, Counts: FleetCounts(g.ToList(), staleBefore)))
                .OrderByDescending(c => c.Counts.Issues)
                .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                .Select(c => {
                    var node = c.Counts.ToJson();
                    node.Insert(0, "client", c.Name);
                    return (JsonNode)node;
                })
                .ToList();

            var result = new JsonObject {
                ["scope"] = site_id is { } s ? $"site {s.ToString(CultureInfo.InvariantCulture)}"
                    : client_id is { } c ? $"client {c.ToString(CultureInfo.InvariantCulture)}" : "all clients",
                ["generated_at"] = now.ToString("O", CultureInfo.InvariantCulture),
                ["stale_days"] = stale_days,
                ["totals"] = FleetCounts(agents, staleBefore).ToJson(),
                ["by_client"] = new JsonArray([.. byClient])
            };
            if (check_details) {
                await AddFailingChecksAsync(client, agents, result, progress, cancellationToken).ConfigureAwait(false);
            }
            McpInteractions.ReportProgress(progress, 1, 1, "Done");
            return ToJson(result);
        }, cancellationToken);
    }

    private static async Task AddFailingChecksAsync(
        TacticalRmmClient client, List<JsonElement> agents, JsonObject result, IProgress<ProgressNotificationValue>? progress,
        CancellationToken cancellationToken) {
        var failing = agents
            .Where(a => FailingChecks(a) > 0 && Str(a, "agent_id") is not null)
            .OrderByDescending(FailingChecks)
            .ToList();
        var toRead = failing.Take(FleetMaxCheckedAgents).ToList();
        var done = 0;
        var unreadable = 0;
        var groups = new Dictionary<(string Type, string Name), List<string>>();
        using var gate = new SemaphoreSlim(FleetCheckParallelism);
        var reads = toRead.Select(async agent => {
            var id = Str(agent, "agent_id")!;
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try {
                var checks = await client.GetCachedAsync<JsonElement>(TacticalRmmCacheTier.Entity, $"/agents/{id}/checks/", null,
                    [TacticalRmmCacheTags.Agent(id), TacticalRmmCacheTags.Checks], cancellationToken).ConfigureAwait(false);
                return (Agent: agent, Checks: (JsonElement?)checks);
            } catch (HttpRequestException) {
                return (Agent: agent, Checks: null);
            } finally {
                gate.Release();
                var read = Interlocked.Increment(ref done);
                McpInteractions.ReportProgress(progress, read, toRead.Count, string.Create(CultureInfo.InvariantCulture,
                    $"Read checks for {read} of {toRead.Count} agents"));
            }
        }).ToList();

        foreach (var (agent, checks) in await Task.WhenAll(reads).ConfigureAwait(false)) {
            if (checks is not { } list) {
                unreadable++;
                continue;
            }
            var hostname = Str(agent, "hostname") ?? Str(agent, "agent_id")!;
            foreach (var check in Rows(list).Where(IsFailing)) {
                var key = (Str(check, "check_type") ?? "unknown", Str(check, "readable_desc") ?? Str(check, "name") ?? "unnamed");
                if (!groups.TryGetValue(key, out var hosts)) {
                    groups[key] = hosts = [];
                }
                if (!hosts.Contains(hostname, StringComparer.Ordinal)) {
                    hosts.Add(hostname);
                }
            }
        }

        result["failing_checks"] = new JsonArray([.. groups
            .OrderByDescending(g => g.Value.Count)
            .ThenBy(g => g.Key.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => (JsonNode)new JsonObject {
                ["check_type"] = g.Key.Type,
                ["check"] = g.Key.Name,
                ["agents"] = g.Value.Count,
                ["examples"] = new JsonArray([.. g.Value.Order(StringComparer.OrdinalIgnoreCase).Take(FleetExamples).Select(h => (JsonNode)h)])
            })]);
        result["checked_agents"] = toRead.Count - unreadable;
        var notChecked = failing.Count - toRead.Count + unreadable;
        if (notChecked > 0) {
            result["unchecked_agents"] = notChecked;
            result["hint"] = "Some agents with failing checks weren't read: narrow with client_id or site_id, or use trmm_list_agent_checks.";
        }
    }

    private static bool IsFailing(JsonElement check) =>
        check.ValueKind == JsonValueKind.Object && check.TryGetProperty("check_result", out var r)
        && string.Equals(Str(r, "status"), "failing", StringComparison.OrdinalIgnoreCase);

    private static int FailingChecks(JsonElement agent) =>
        agent.TryGetProperty("checks", out var c) && c.ValueKind == JsonValueKind.Object
        && c.TryGetProperty("failing", out var f) && f.TryGetInt32(out var n) ? n : 0;

    private static FleetCount FleetCounts(List<JsonElement> agents, DateTimeOffset staleBefore) {
        int Status(string status) => agents.Count(a => string.Equals(Str(a, "status"), status, StringComparison.OrdinalIgnoreCase));
        return new FleetCount(
            agents.Count,
            Status("online"),
            Status("offline"),
            Status("overdue"),
            agents.Count(a => DateTimeOffset.TryParse(Str(a, "last_seen"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var seen)
                && seen < staleBefore),
            agents.Count(a => Bool(a, "needs_reboot") == true),
            agents.Count(a => Bool(a, "has_patches_pending") == true),
            agents.Count(a => Bool(a, "maintenance_mode") == true),
            agents.Count(a => FailingChecks(a) > 0));
    }

    private sealed record FleetCount(
        int Agents, int Online, int Offline, int Overdue, int Stale, int NeedsReboot, int PatchesPending, int Maintenance, int FailingChecks) {
        public int Issues => Offline + Overdue + NeedsReboot + PatchesPending + FailingChecks;

        public JsonObject ToJson() => new() {
            ["agents"] = Agents,
            ["online"] = Online,
            ["offline"] = Offline,
            ["overdue"] = Overdue,
            ["stale"] = Stale,
            ["needs_reboot"] = NeedsReboot,
            ["patches_pending"] = PatchesPending,
            ["maintenance_mode"] = Maintenance,
            ["failing_checks"] = FailingChecks
        };
    }
}
