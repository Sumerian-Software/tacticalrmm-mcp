using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using TacticalRmmMcp.Modules.TacticalRmm.Services;

namespace TacticalRmmMcp.Modules.Mcp;

/// <summary>
/// Re-reads what a write changed, bypassing the read cache, and reports the targets that didn't end up in the
/// requested state. A failed read-back is reported, never thrown: the write itself already happened.
/// </summary>
internal static class WriteReadBack {
    internal const int MaxAlerts = 50;
    internal const int MaxListed = 20;
    private const int Parallelism = 8;

    internal static async Task<JsonObject> MaintenanceModeAsync(
        TacticalRmmClient client, bool enabled, string? agentId, int? siteId, int? clientId, CancellationToken cancellationToken) {
        try {
            List<JsonElement> agents;
            if (agentId is not null) {
                agents = [await client.GetAsync<JsonElement>($"/agents/{agentId}/", cancellationToken: cancellationToken).ConfigureAwait(false)];
            } else {
                var query = new Dictionary<string, string>(StringComparer.Ordinal) {
                    [siteId is null ? "client" : "site"] = (siteId ?? clientId!.Value).ToString(CultureInfo.InvariantCulture)
                };
                agents = TacticalRmmMcpTools.Rows(await client.GetAsync<JsonElement>("/agents/", query, cancellationToken).ConfigureAwait(false));
            }
            var readable = agents.Where(a => a.ValueKind == JsonValueKind.Object).ToList();
            var notApplied = readable
                .Where(a => Flag(a, "maintenance_mode") != enabled)
                .Select(a => (JsonNode)new JsonObject {
                    ["agent_id"] = Text(a, "agent_id") ?? agentId,
                    ["hostname"] = Text(a, "hostname"),
                    ["maintenance_mode"] = Flag(a, "maintenance_mode")
                })
                .ToList();
            return Result(readable.Count, notApplied, notChecked: agents.Count - readable.Count);
        } catch (Exception ex) when (IsReadFailure(ex, cancellationToken)) {
            return Failed(ex);
        }
    }

    internal static async Task<JsonObject> AlertsAsync(
        TacticalRmmClient client, IReadOnlyList<int> ids, string verb, CancellationToken cancellationToken) {
        var toCheck = ids.Take(MaxAlerts).ToList();
        var notApplied = new List<JsonNode>();
        var failures = 0;
        using var gate = new SemaphoreSlim(Parallelism);
        var reads = toCheck.Select(async id => {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try {
                var alert = await client.GetAsync<JsonElement>($"/alerts/{id.ToString(CultureInfo.InvariantCulture)}/",
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                return (Id: id, Alert: (JsonElement?)alert, Failed: false);
            } catch (Exception ex) when (IsReadFailure(ex, cancellationToken)) {
                return (Id: id, Alert: null, Failed: true);
            } finally {
                gate.Release();
            }
        }).ToList();
        foreach (var (id, alert, failed) in await Task.WhenAll(reads).ConfigureAwait(false)) {
            if (failed || alert is not { ValueKind: JsonValueKind.Object } a) {
                failures++;
                continue;
            }
            var (field, expected) = verb switch {
                "resolve" => ("resolved", true),
                "snooze" => ("snoozed", true),
                _ => ("snoozed", false)
            };
            var actual = Flag(a, field);
            if (actual != expected) {
                notApplied.Add(new JsonObject { ["id"] = id, [field] = actual });
            }
        }
        var result = Result(toCheck.Count - failures, notApplied, notChecked: ids.Count - toCheck.Count + failures);
        if (failures > 0) {
            result["error"] = string.Create(CultureInfo.InvariantCulture, $"{failures} alert(s) couldn't be read back");
        }
        return result;
    }

    internal static async Task<JsonObject> ServiceAsync(
        TacticalRmmClient client, string agentId, string service, string verb, CancellationToken cancellationToken) {
        try {
            var services = TacticalRmmMcpTools.Rows(
                await client.GetAsync<JsonElement>($"/services/{agentId}/", cancellationToken: cancellationToken).ConfigureAwait(false));
            var match = services.FirstOrDefault(s => string.Equals(Text(s, "name"), service, StringComparison.OrdinalIgnoreCase));
            var expected = verb == "stop" ? "stopped" : "running";
            if (match.ValueKind != JsonValueKind.Object) {
                return Result(0, [], notChecked: 1, error: $"service {service} wasn't in the agent's service list");
            }
            var status = Text(match, "status");
            List<JsonNode> notApplied = string.Equals(status, expected, StringComparison.OrdinalIgnoreCase)
                ? []
                : [new JsonObject { ["service"] = service, ["status"] = status, ["expected"] = expected }];
            return Result(1, notApplied, notChecked: 0);
        } catch (Exception ex) when (IsReadFailure(ex, cancellationToken)) {
            return Failed(ex);
        }
    }

    private static JsonObject Result(int checkedCount, List<JsonNode> notApplied, int notChecked, string? error = null) {
        var result = new JsonObject {
            ["checked"] = checkedCount,
            ["applied"] = checkedCount - notApplied.Count,
            ["not_applied"] = notApplied.Count
        };
        if (notApplied.Count > 0) {
            result["not_applied_items"] = new JsonArray([.. notApplied.Take(MaxListed)]);
        }
        if (notChecked > 0) {
            result["unchecked"] = notChecked;
        }
        if (error is not null) {
            result["error"] = error;
        }
        return result;
    }

    private static JsonObject Failed(Exception ex) => new() {
        ["checked"] = 0,
        ["error"] = ex is TacticalRmmApiException api && api.StatusCode is { } status
            ? string.Create(CultureInfo.InvariantCulture, $"read-back failed: HTTP {(int)status}")
            : "read-back failed: " + ex.GetType().Name
    };

    private static bool IsReadFailure(Exception ex, CancellationToken cancellationToken) =>
        ex is HttpRequestException or JsonException || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested);

    private static bool? Flag(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean() : null;

    private static string? Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
