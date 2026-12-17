using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TacticalRmmMcp.Modules.TacticalRmm.Endpoints;

namespace TacticalRmmMcp.Modules.TacticalRmm.Events;

/// <summary>Reduces webhook deliveries to inbox entries. The alert message, hostname and every other field are dropped.</summary>
internal static class EventInboxDeliveries {
    private const int MaxEventNameLength = 60;
    private const int MaxDeliveryIdLength = 64;
    private const int MaxClassifierLength = 32;

    internal static readonly string[] KnownEvents = ["alert.failure", "alert.resolved"];

    internal static List<InboxDelivery> Parse(byte[] body) {
        try {
            using var doc = JsonDocument.Parse(body);
            var items = doc.RootElement.ValueKind == JsonValueKind.Array
                ? doc.RootElement.EnumerateArray().ToList()
                : [doc.RootElement];
            return items.Where(i => i.ValueKind == JsonValueKind.Object).Select(Read).ToList();
        } catch (JsonException) {
            return [];
        }
    }

    internal static string RecordTypeName(WebhookRecordType type) => type switch {
        WebhookRecordType.Alert => "alert",
        WebhookRecordType.Agent => "agent",
        _ => "unknown"
    };

    internal static readonly string[] RecordTypes = ["alert", "agent", "unknown"];

    private static InboxDelivery Read(JsonElement item) {
        var record = TacticalRmmWebhookEvents.Read(item);
        var deliveryId = DeliveryId(item);
        var eventName = EventName(item);
        return new InboxDelivery(
            DedupeKey(item, deliveryId, eventName, record),
            deliveryId,
            eventName,
            RecordTypeName(record.Type),
            record.AlertId,
            record.AgentId,
            Classifier(item, "severity"),
            Classifier(item, "alert_type"),
            Timestamp(item));
    }

    // An alert fails and resolves once per id, so alert+event dedupes retries without a delivery id.
    private static string DedupeKey(JsonElement item, string? deliveryId, string? eventName, WebhookRecord record) =>
        deliveryId is not null ? "id:" + deliveryId
        : record is { Type: WebhookRecordType.Alert, AlertId: { } alertId }
            ? "alert:" + alertId.ToString(CultureInfo.InvariantCulture) + ":" + (eventName ?? "")
            : "body:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(item.GetRawText())));

    private static string? DeliveryId(JsonElement item) {
        if (!item.TryGetProperty("delivery_id", out var id)) {
            return null;
        }
        var value = id.ValueKind switch {
            JsonValueKind.String => id.GetString(),
            JsonValueKind.Number => id.GetRawText(),
            _ => null
        };
        return value is { Length: > 0 and <= MaxDeliveryIdLength } && value.All(IsIdChar) ? value : null;
    }

    private static bool IsIdChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '_';

    private static string? EventName(JsonElement item) {
        if (!item.TryGetProperty("event", out var evt) || evt.ValueKind != JsonValueKind.String) {
            return null;
        }
        var normalized = Normalize(evt.GetString() ?? "");
        return normalized.Length == 0 ? null
            : normalized.Length > MaxEventNameLength ? normalized[..MaxEventNameLength]
            : normalized;
    }

    private static string? Classifier(JsonElement item, string name) {
        if (!item.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String) {
            return null;
        }
        var text = Normalize(value.GetString() ?? "");
        return text is { Length: > 0 and <= MaxClassifierLength } ? text : null;
    }

    private static string Normalize(string name) {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name.Trim().ToLowerInvariant()) {
            if (char.IsAsciiLetterOrDigit(c) || c is '.' or '_') {
                sb.Append(c);
            } else if (sb.Length > 0 && sb[^1] != '_') {
                sb.Append('_');
            }
        }
        return sb.ToString().TrimEnd('_');
    }

    private static DateTimeOffset? Timestamp(JsonElement item) =>
        item.TryGetProperty("timestamp", out var ts) && ts.ValueKind == JsonValueKind.String &&
        DateTimeOffset.TryParse(ts.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed.ToUniversalTime()
            : null;
}
