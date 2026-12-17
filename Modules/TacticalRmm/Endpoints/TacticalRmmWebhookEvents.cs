using System.Globalization;
using System.Text.Json;
using TacticalRmmMcp.Modules.TacticalRmm.Caching;

namespace TacticalRmmMcp.Modules.TacticalRmm.Endpoints;

internal enum WebhookRecordType {
    Unknown,
    Alert,
    Agent
}

internal readonly record struct WebhookRecord(WebhookRecordType Type, int? AlertId, string? AgentId) {
    /// <summary>The cache tags this change evicts, or null when it needs tenant-wide eviction.</summary>
    internal IReadOnlyList<string>? Tags => Type switch {
        WebhookRecordType.Alert => [
            .. AlertId is { } id ? [TacticalRmmCacheTags.Alert(id)] : Array.Empty<string>(),
            TacticalRmmCacheTags.Alerts,
            TacticalRmmCacheTags.Resource(TacticalRmmCacheTags.ChecksArea),
            .. AgentId is { } agent ? [TacticalRmmCacheTags.Agent(agent)] : Array.Empty<string>(),
            TacticalRmmCacheTags.Agents
        ],
        WebhookRecordType.Agent when AgentId is { } agent => [TacticalRmmCacheTags.Agent(agent), TacticalRmmCacheTags.Agents],
        _ => null
    };

    public override string ToString() => Type switch {
        WebhookRecordType.Alert => "alert" + (AlertId is { } id ? ":" + id.ToString(CultureInfo.InvariantCulture) : ""),
        WebhookRecordType.Agent => "agent" + (AgentId is { } agent ? ":" + agent : ""),
        _ => "unknown"
    };
}

/// <summary>
/// Reads which record a Tactical RMM URL-action webhook is about. Tactical RMM sends whatever body the URL action
/// templates, so the documented template (event, alert_id, agent_id, ...) is what this expects.
/// </summary>
internal static class TacticalRmmWebhookEvents {
    internal const int MaxAgentIdLength = 128;

    internal static List<WebhookRecord> Parse(byte[] body) {
        try {
            using var doc = JsonDocument.Parse(body);
            var items = doc.RootElement.ValueKind == JsonValueKind.Array
                ? doc.RootElement.EnumerateArray().ToList()
                : [doc.RootElement];
            return items.Where(i => i.ValueKind == JsonValueKind.Object).Select(Read).Distinct().ToList();
        } catch (JsonException) {
            return [];
        }
    }

    internal static WebhookRecord Read(JsonElement item) {
        var alertId = item.TryGetProperty("alert_id", out var alert) ? PositiveInt(alert) : null;
        var agentId = item.TryGetProperty("agent_id", out var agent) ? AgentId(agent) : null;
        var eventName = item.TryGetProperty("event", out var evt) && evt.ValueKind == JsonValueKind.String ? evt.GetString() : null;
        var isAlert = alertId is not null || eventName?.StartsWith("alert", StringComparison.OrdinalIgnoreCase) == true;
        return isAlert
            ? new WebhookRecord(WebhookRecordType.Alert, alertId, agentId)
            : agentId is not null
                ? new WebhookRecord(WebhookRecordType.Agent, null, agentId)
                : new WebhookRecord(WebhookRecordType.Unknown, null, null);
    }

    internal static string? AgentId(JsonElement value) {
        var text = value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() : null;
        return text is { Length: > 0 and <= MaxAgentIdLength } && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            ? text
            : null;
    }

    internal static int? PositiveInt(JsonElement value) => value.ValueKind switch {
        JsonValueKind.Number when value.TryGetInt32(out var n) && n > 0 => n,
        JsonValueKind.String when int.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var s) && s > 0 => s,
        _ => null
    };
}
