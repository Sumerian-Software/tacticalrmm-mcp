using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TacticalRmmMcp.Modules.Authentication.Services;
using TacticalRmmMcp.Modules.Common.Models;
using TacticalRmmMcp.Modules.Mcp;
using TacticalRmmMcp.Modules.TacticalRmm.Events;

namespace TacticalRmmMcp.Modules.Triggers;

/// <summary>
/// Builds ID-only CloudEvents 1.0 envelopes and computes/verifies HMAC-SHA256 webhook signatures.
/// No alert messages, hostnames, user names or secrets are ever placed in outbound CloudEvents.
/// </summary>
internal static class TriggerCloudEvent {
    internal const string ContentType = "application/cloudevents+json";
    internal const string TimestampHeader = "X-TacticalRmmMcp-Timestamp";
    internal const string SignatureHeader = "X-TacticalRmmMcp-Signature";
    internal const string TriggerHeader = "X-TacticalRmmMcp-Trigger";
    internal const string SignatureVersionPrefix = "v1=";

    private static readonly JsonSerializerOptions SerializerOptions = new() {
        WriteIndented = false
    };

    internal static (string CloudEventId, string JsonBody) BuildForEvent(
        AppConfig appConfig,
        string tenant,
        TriggerDefinition trigger,
        InboxDelivery delivery,
        DateTimeOffset now,
        bool manual = false,
        string? eventId = null) {
        var id = NewId();
        var recordType = delivery.RecordType;
        var eventName = delivery.Event is { } e && e.StartsWith(recordType + ".", StringComparison.Ordinal) ? e[(recordType.Length + 1)..] : delivery.Event;
        var eventSlug = NormalizeSlug(eventName);
        var type = manual
            ? "com.tacticalrmm.mcp.trigger.manual"
            : string.IsNullOrEmpty(eventSlug)
                ? $"com.tacticalrmm.mcp.event.{recordType}"
                : $"com.tacticalrmm.mcp.event.{recordType}.{eventSlug}";
        var subject = delivery.RecordId is { } rid and > 0
            ? $"{recordType}/{rid.ToString(CultureInfo.InvariantCulture)}"
            : recordType;

        var data = BaseData(appConfig, tenant, trigger, manual ? "manual" : "event");
        if (delivery.DeliveryId is not null) {
            data["delivery_id"] = delivery.DeliveryId;
        }
        if (delivery.Event is not null) {
            data["event"] = delivery.Event;
        }
        data["record_type"] = recordType;
        if (delivery.RecordId is { } recId and > 0) {
            data["record_id"] = recId;
            if (ResourceUriFor(recordType, recId) is { } uri) {
                data["resource_uri"] = uri;
            }
        }
        if (delivery.AgentId is { } agentId) {
            data["agent_id"] = agentId;
            data["agent_resource_uri"] = TacticalRmmMcpResources.AgentUri(agentId);
        }
        if (delivery.Severity is { } severity) {
            data["severity"] = severity;
        }
        if (delivery.AlertType is { } alertType) {
            data["alert_type"] = alertType;
        }
        if (ReadWithFor(recordType) is { } readWith) {
            data["read_with"] = readWith;
        }
        if (eventId is not null) {
            data["event_id"] = eventId;
        }
        data["claim_with"] = "trmm_events_claim";
        if (recordType == "alert") {
            data["action_with"] = "trmm_update_alert";
        }

        return (id, SerializeEnvelope(appConfig, id, type, subject, now, data));
    }

    /// <summary>A manual fire of an on-demand trigger with no record: only the trigger's own data.</summary>
    internal static (string CloudEventId, string JsonBody) BuildForOnDemand(
        AppConfig appConfig,
        string tenant,
        TriggerDefinition trigger,
        DateTimeOffset now) {
        var id = NewId();
        var data = BaseData(appConfig, tenant, trigger, "manual");
        data["read_with"] = "trmm_list_alerts";
        return (id, SerializeEnvelope(appConfig, id, "com.tacticalrmm.mcp.trigger.manual", $"trigger/{trigger.Name}", now, data));
    }

    internal static (string CloudEventId, string JsonBody) BuildForSchedule(
        AppConfig appConfig,
        string tenant,
        TriggerDefinition trigger,
        DateTimeOffset scheduledAtUtc,
        bool manual = false) {
        var id = NewId();
        var type = manual ? "com.tacticalrmm.mcp.trigger.manual" : "com.tacticalrmm.mcp.schedule.triggered";
        var subject = $"schedule/{trigger.Name}";
        var data = BaseData(appConfig, tenant, trigger, manual ? "manual" : "schedule");
        data["schedule"] = trigger.Schedule;
        data["timezone"] = trigger.ResolvedTimeZone.Id;
        data["scheduled_at"] = scheduledAtUtc.ToString("O", CultureInfo.InvariantCulture);
        data["read_with"] = "trmm_list_alerts";

        return (id, SerializeEnvelope(appConfig, id, type, subject, scheduledAtUtc, data));
    }

    internal static (string Timestamp, string Signature) Sign(string secret, string jsonBody, DateTimeOffset now) {
        ArgumentException.ThrowIfNullOrEmpty(secret);
        var ts = now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var payload = Encoding.UTF8.GetBytes($"{ts}.{jsonBody}");
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), payload);
        return (ts, SignatureVersionPrefix + Convert.ToHexStringLower(mac));
    }

    internal static bool Verify(
        string secret,
        string? timestampHeader,
        string? signatureHeader,
        string jsonBody,
        DateTimeOffset now,
        TimeSpan maxSkew) {
        if (string.IsNullOrEmpty(secret) ||
            string.IsNullOrWhiteSpace(timestampHeader) ||
            string.IsNullOrWhiteSpace(signatureHeader) ||
            !signatureHeader.StartsWith(SignatureVersionPrefix, StringComparison.Ordinal) ||
            !long.TryParse(timestampHeader.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ts)) {
            return false;
        }
        var sentAt = DateTimeOffset.FromUnixTimeSeconds(ts);
        if ((now - sentAt).Duration() > maxSkew) {
            return false;
        }
        var expectedHex = Convert.ToHexStringLower(
            HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{ts.ToString(CultureInfo.InvariantCulture)}.{jsonBody}")));
        var presentedHex = signatureHeader[SignatureVersionPrefix.Length..].Trim().ToLowerInvariant();
        var expectedBytes = Encoding.UTF8.GetBytes(expectedHex);
        var presentedBytes = Encoding.UTF8.GetBytes(presentedHex);
        return expectedBytes.Length == presentedBytes.Length &&
            CryptographicOperations.FixedTimeEquals(expectedBytes, presentedBytes);
    }

    private static JsonObject BaseData(AppConfig appConfig, string tenant, TriggerDefinition trigger, string kind) {
        var data = new JsonObject {
            ["trigger"] = trigger.Name,
            ["kind"] = kind,
            ["tenant"] = tenant,
            ["mcp_url"] = OAuthDiscovery.ResolveMcpResourceUrl(appConfig)
        };
        if (trigger.Skill is not null) {
            data["skill"] = trigger.Skill;
        }
        if (trigger.Metadata is not null) {
            data["metadata"] = trigger.Metadata.DeepClone();
        }
        return data;
    }

    private static string SerializeEnvelope(
        AppConfig appConfig,
        string id,
        string type,
        string subject,
        DateTimeOffset time,
        JsonObject data) {
        var envelope = new JsonObject {
            ["specversion"] = "1.0",
            ["id"] = id,
            ["source"] = AppConfigRuntime.ResolvePublicBaseUrl(appConfig),
            ["type"] = type,
            ["time"] = time.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            ["subject"] = subject,
            ["datacontenttype"] = "application/json",
            ["data"] = data
        };
        return envelope.ToJsonString(SerializerOptions);
    }

    private static string NewId() => "tr_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));

    private static string? ResourceUriFor(string recordType, int id) => recordType switch {
        "alert" => TacticalRmmMcpResources.AlertUri(id),
        _ => null
    };

    private static string? ReadWithFor(string recordType) => recordType switch {
        "alert" => "trmm_get_alert",
        "agent" => "trmm_get_agent",
        _ => null
    };

    private static string NormalizeSlug(string? value) {
        if (string.IsNullOrWhiteSpace(value)) {
            return "";
        }
        var sb = new StringBuilder(value.Length);
        foreach (var c in value.ToLowerInvariant()) {
            if (char.IsAsciiLetterOrDigit(c)) {
                sb.Append(c);
            } else if (sb.Length > 0 && sb[^1] != '_') {
                sb.Append('_');
            }
        }
        return sb.ToString().TrimEnd('_');
    }
}
