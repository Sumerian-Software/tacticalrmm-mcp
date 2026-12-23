using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace TacticalRmmMcp.Modules.Mcp;

internal enum ElicitationOutcome {
    Unsupported,
    Confirmed,
    Declined,
    Failed
}

/// <summary>Asks the person using the MCP client to confirm something, in the client's own prompt.</summary>
internal interface IUserConfirmation {
    Task<ElicitationOutcome> ConfirmAsync(McpServer? server, string message, CancellationToken cancellationToken);
}

internal sealed class ElicitationUserConfirmation : IUserConfirmation {
    public Task<ElicitationOutcome> ConfirmAsync(McpServer? server, string message, CancellationToken cancellationToken) =>
        McpInteractions.TryConfirmAsync(server, message, cancellationToken);
}

/// <summary>
/// Helpers for optional standard MCP client interactions: progress notifications (<c>notifications/progress</c>)
/// and interactive form elicitation (<c>elicitation/create</c>) with transparent fallback.
/// </summary>
internal static class McpInteractions {
    internal static void ReportProgress(
        IProgress<ProgressNotificationValue>? progress, float current, float total, string message) {
        progress?.Report(new ProgressNotificationValue {
            Progress = current,
            Total = total,
            Message = message
        });
    }

    internal static bool CanAsk(McpServer? server) => server?.ClientCapabilities?.Elicitation?.Form is not null;

    internal static async Task<ElicitationOutcome> TryConfirmAsync(
        McpServer? server, string message, CancellationToken cancellationToken) {
        if (!CanAsk(server)) {
            return ElicitationOutcome.Unsupported;
        }
        try {
            var request = new ElicitRequestParams {
                Message = message,
                RequestedSchema = new ElicitRequestParams.RequestSchema {
                    Properties = {
                        ["confirm"] = new ElicitRequestParams.BooleanSchema {
                            Title = "Confirm",
                            Description = "Check to proceed with this Tactical RMM change.",
                            Default = false
                        }
                    },
                    Required = ["confirm"]
                }
            };
            var result = await server!.ElicitAsync(request, cancellationToken).ConfigureAwait(false);
            if (!result.IsAccepted || result.Content is null || !result.Content.TryGetValue("confirm", out var value)) {
                return ElicitationOutcome.Declined;
            }
            return value.ValueKind == JsonValueKind.True ? ElicitationOutcome.Confirmed : ElicitationOutcome.Declined;
        } catch (Exception ex) when (ex is McpException or InvalidOperationException or NotSupportedException) {
            return ElicitationOutcome.Failed;
        }
    }

    /// <summary>Drops the confirmation token from a dry run so only a person, not the model, can approve the write.</summary>
    internal static string WithoutConfirmationToken(string json, string nextStep) {
        try {
            if (System.Text.Json.Nodes.JsonNode.Parse(json) is not System.Text.Json.Nodes.JsonObject root || !root.ContainsKey("confirmation_token")) {
                return json;
            }
            root.Remove("confirmation_token");
            root.Remove("expires_at");
            root["next_step"] = nextStep;
            return root.ToJsonString(TacticalRmmMcpConstants.ToolJsonOptions);
        } catch (JsonException) {
            return json;
        }
    }

    private const int PromptDetailChars = 600;
    internal const int MaxPromptBodyChars = 10_000;

    internal static string Clip(string text) => text.Length <= PromptDetailChars ? text : text[..PromptDetailChars] + "…";

    /// <summary>False when the prompt can't show the whole body, so the person would approve something they can't see.</summary>
    internal static bool FitsPrompt(string dryRun) {
        using var doc = JsonDocument.Parse(dryRun);
        return !doc.RootElement.TryGetProperty("truncated", out _)
            && (!doc.RootElement.TryGetProperty("body", out var body) || body.GetRawText().Length <= MaxPromptBodyChars);
    }

    internal static bool TryExtractPendingConfirmation(string json, out string token, out string summary) {
        token = "";
        summary = "";
        try {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("confirmation_token", out var tokenEl)
                || tokenEl.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(tokenEl.GetString())) {
                return false;
            }
            token = tokenEl.GetString()!;
            var op = root.TryGetProperty("operation", out var opEl) && opEl.ValueKind == JsonValueKind.String
                ? opEl.GetString()
                : "Tactical RMM write";
            var tier = root.TryGetProperty("tier", out var tierEl) && tierEl.ValueKind == JsonValueKind.String
                ? tierEl.GetString()
                : "write";
            var reason = root.TryGetProperty("reason", out var reasonEl) && reasonEl.ValueKind == JsonValueKind.String
                ? reasonEl.GetString()
                : null;
            var request = root.TryGetProperty("request", out var requestEl) && requestEl.ValueKind == JsonValueKind.String
                ? requestEl.GetString()
                : op;
            var text = new System.Text.StringBuilder($"Confirm Tactical RMM {request} (risk tier: {tier}).");
            if (reason is { Length: > 0 }) {
                text.Append(" Reason: ").Append(reason);
            }
            if (root.TryGetProperty("target", out var target) && target.ValueKind != JsonValueKind.Null) {
                text.Append("\nTarget: ").Append(Clip(target.GetRawText()));
            }
            if (root.TryGetProperty("body", out var body) && body.ValueKind != JsonValueKind.Null) {
                text.Append("\nBody: ").Append(body.GetRawText());
            }
            if (root.TryGetProperty("hidden_fields", out var hidden)) {
                text.Append("\nHidden here but sent: ").Append(hidden.GetRawText());
            }
            summary = text.ToString();
            return true;
        } catch (JsonException) {
            return false;
        }
    }
}
