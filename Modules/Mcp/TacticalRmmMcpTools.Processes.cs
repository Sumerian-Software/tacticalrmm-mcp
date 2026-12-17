using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Server;
using TacticalRmmMcp.Modules.Common.Models;
using TacticalRmmMcp.Modules.TacticalRmm.Services;

namespace TacticalRmmMcp.Modules.Mcp;

internal partial class TacticalRmmMcpTools {
    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List running processes on an agent, read live (it must be online): the top ones by memory or CPU, " +
                 "with totals for the whole machine. Use search to find a process by name.")]
    public static Task<string> TrmmListAgentProcesses(
        TacticalRmmClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Agent id")] string agent_id,
        [Description("memory (default) or cpu")] string sort = "memory",
        [Description("Optional case-insensitive substring of the process name or user")] string? search = null,
        [Description("Processes to return (1-1000, default 25)")] int limit = 25,
        CancellationToken cancellationToken = default) {
        var id = AgentId(agent_id);
        var byCpu = (sort ?? "").Trim().ToLowerInvariant() switch {
            "memory" or "mem" => false,
            "cpu" => true,
            _ => throw new ToolInputException("sort must be memory or cpu")
        };
        var max = Limit(limit);
        var needle = Blank(search);
        return WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var data = await client.GetAsync<JsonElement>($"/agents/{id}/processes/", cancellationToken: cancellationToken).ConfigureAwait(false);
            var all = Rows(data).Select(Process.From).ToList();
            var matching = all.Where(p => needle is null || Contains(p.Name, needle) || Contains(p.User, needle))
                .OrderByDescending(p => byCpu ? p.Cpu : p.MemoryBytes)
                .ToList();
            var extra = new JsonObject {
                ["processes_running"] = all.Count,
                ["memory_used_mb"] = Mb(all.Sum(p => p.MemoryBytes)),
                ["cpu_percent_total"] = Math.Round(all.Sum(p => p.Cpu), 1),
                ["sorted_by"] = byCpu ? "cpu" : "memory"
            };
            var rows = matching.Take(max).Select(p => JsonSerializer.SerializeToElement(new {
                name = p.Name, pid = p.Pid, memory_mb = Mb(p.MemoryBytes), cpu_percent = p.Cpu, user = p.User
            })).ToList();
            return RenderRows("processes", rows, null, extra, matching.Count);
        }, cancellationToken);
    }

    private static double Mb(long bytes) => Math.Round(bytes / 1048576.0, 1);

    private sealed record Process(string Name, int? Pid, long MemoryBytes, double Cpu, string? User) {
        internal static Process From(JsonElement e) => new(
            Str(e, "name") ?? "",
            Int(e, "pid"),
            e.TryGetProperty("membytes", out var m) && m.TryGetInt64(out var bytes) ? bytes : 0,
            e.TryGetProperty("cpu_percent", out var c) ? c.ValueKind switch {
                JsonValueKind.Number => c.GetDouble(),
                JsonValueKind.String when double.TryParse(c.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) => v,
                _ => 0
            } : 0,
            Str(e, "username"));
    }
}
