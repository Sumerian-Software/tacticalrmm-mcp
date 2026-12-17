using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Server;
using TacticalRmmMcp.Modules.Common.Models;
using TacticalRmmMcp.Modules.TacticalRmm.RawApi;
using TacticalRmmMcp.Modules.TacticalRmm.Services;

namespace TacticalRmmMcp.Modules.Mcp;

internal partial class TacticalRmmMcpTools {
    private static readonly string[] EventLogs = ["System", "Application", "Security"];

    // Tactical RMM gives the agent 180 s to read the Security log, and 30 s for the others.
    private static readonly TimeSpan SecurityLogWait = TimeSpan.FromSeconds(190);

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Read a Windows event log from an agent, live (it must be online): errors and warnings by default, " +
                 "identical events merged with a count, plus totals per level and the commonest events left out.")]
    public static Task<string> TrmmGetEventLog(
        TacticalRmmClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Agent id")] string agent_id,
        [Description("System (default), Application or Security")] string log = "System",
        [Description("Days back to read (1-30, default 1)")] int days = 1,
        [Description("Lowest level to include: error, warning (default) or all")] string level = "warning",
        [Description("Optional case-insensitive substring of the event source")] string? source = null,
        [Description("Optional event id")] int? event_id = null,
        [Description("Optional case-insensitive substring of the message")] string? search = null,
        [Description("Max lines to return after merging (1-500, default 50)")] int limit = 50,
        [Description("Characters of each message to keep (50-2000, default 300)")] int message_chars = 300,
        CancellationToken cancellationToken = default) {
        var id = AgentId(agent_id);
        var logName = EventLogs.FirstOrDefault(l => string.Equals(l, log?.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new ToolInputException("log must be System, Application or Security");
        var minRank = (level ?? "").Trim().ToLowerInvariant() switch {
            "error" => 2,
            "warning" => 1,
            "all" => 0,
            _ => throw new ToolInputException("level must be error, warning or all")
        };
        if (days is < 1 or > 30) {
            throw new ToolInputException("days must be 1-30");
        }
        var max = Limit(limit);
        var chars = message_chars is >= 50 and <= 2000 ? message_chars : throw new ToolInputException("message_chars must be 50-2000");
        var sourceNeedle = Blank(source);
        var searchNeedle = Blank(search);

        return WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            if (logName == "Security") {
                client.RequestTimeout = SecurityLogWait;
            }
            var data = await client.GetAsync<JsonElement>($"/agents/{id}/eventlog/{logName}/{days}/", cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            var events = Rows(data).Select(WindowsEvent.From).ToList();
            return RenderEventLog(logName, days, events, minRank, sourceNeedle, event_id, searchNeedle, max, chars);
        }, cancellationToken);
    }

    internal static string RenderEventLog(
        string log, int days, IReadOnlyList<WindowsEvent> events, int minRank, string? source, int? eventId, string? search, int limit, int chars) {
        var matching = events.Where(e => e.Rank >= minRank
                && (source is null || Contains(e.Source, source))
                && (eventId is null || e.EventId == eventId)
                && (search is null || Contains(e.Message, search)))
            .ToList();
        var groups = matching
            .GroupBy(e => (e.Type, e.Source, e.EventId, e.Message))
            .Select(g => (Key: g.Key, Count: g.Count(), First: g.Min(e => e.Time)!, Last: g.Max(e => e.Time)!))
            .OrderByDescending(g => g.Last, StringComparer.Ordinal)
            .ToList();

        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"{log} log, last {days} day{(days == 1 ? "" : "s")}: {events.Count} events (")
            .AppendJoin(", ", events.GroupBy(e => e.Type).OrderByDescending(g => g.Max(e => e.Rank)).ThenByDescending(g => g.Count())
                .Select(g => $"{g.Key} {g.Count()}"))
            .Append(").\n");
        var filter = minRank switch { 2 => "errors", 1 => "errors and warnings", _ => "all levels" };
        text.Append(CultureInfo.InvariantCulture, $"Matching {filter}");
        if (source is not null) { text.Append(CultureInfo.InvariantCulture, $", source~\"{source}\""); }
        if (eventId is not null) { text.Append(CultureInfo.InvariantCulture, $", event_id={eventId}"); }
        if (search is not null) { text.Append(CultureInfo.InvariantCulture, $", message~\"{search}\""); }
        text.Append(CultureInfo.InvariantCulture, $": {matching.Count} events as {groups.Count} distinct");
        if (groups.Count > limit) {
            text.Append(CultureInfo.InvariantCulture, $", showing the newest {limit} (raise limit or narrow the filters)");
        }
        text.Append(".\n");

        if (groups.Count > 0) {
            text.Append("\nlast_time (UTC) | count | level | source | event_id | message\n");
            foreach (var g in groups.Take(limit)) {
                text.Append(g.Last).Append(" | ").Append(g.Count == 1 ? "1" : $"{g.Count} since {g.First}")
                    .Append(" | ").Append(g.Key.Type).Append(" | ").Append(g.Key.Source)
                    .Append(" | ").Append(g.Key.EventId).Append(" | ").Append(Clip(g.Key.Message, chars)).Append('\n');
            }
        }

        var omitted = events.Except(matching).GroupBy(e => (e.Type, e.Source, e.EventId)).OrderByDescending(g => g.Count()).Take(5).ToList();
        if (omitted.Count > 0) {
            text.Append("\nMost frequent events not shown: ")
                .AppendJoin("; ", omitted.Select(g => $"{g.Count()}x {g.Key.Type} {g.Key.Source} {g.Key.EventId}"))
                .Append('\n');
        }

        var result = text.ToString();
        return result.Length <= ApiOutputLimiter.MaxChars
            ? result
            : result[..ApiOutputLimiter.RenderChars] + "\n[truncated: lower limit or message_chars]";
    }

    private static string Clip(string message, int chars) {
        var flat = string.Join(' ', message.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return flat.Length <= chars ? flat : flat[..chars] + "…";
    }

    internal sealed record WindowsEvent(string Type, string Source, int? EventId, string Time, string Message) {
        internal int Rank => Type switch {
            "CRITICAL" or "ERROR" => 2,
            "WARNING" or "AUDIT_FAILURE" => 1,
            _ => 0
        };

        internal static WindowsEvent From(JsonElement e) {
            var time = Str(e, "time") ?? "";
            return new WindowsEvent(
                (Str(e, "eventType") ?? "UNKNOWN").ToUpperInvariant(),
                Str(e, "source") ?? "",
                Int(e, "eventID"),
                time.Length >= 19 ? time[..19] : time,
                Str(e, "message") ?? "");
        }
    }
}
