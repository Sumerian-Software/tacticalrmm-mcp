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

/// <summary>
/// Helpers for optional standard MCP client interactions: progress notifications (<c>notifications/progress</c>)
/// and interactive form elicitation (<c>elicitation/create</c>) with transparent fallback.
/// </summary>
internal static class McpInteractions {
    private const string ConfirmKey = "confirm";
    private const string SessionlessProtocol = "2026-07-28";

    internal static void ReportProgress(
        IProgress<ProgressNotificationValue>? progress, float current, float total, string message) {
        progress?.Report(new ProgressNotificationValue {
            Progress = current,
            Total = total,
            Message = message
        });
    }

    internal static bool CanAsk(McpServer? server) => server?.ClientCapabilities?.Elicitation?.Form is not null;

    /// <summary>
    /// Asks the person using the client. Clients on the sessionless protocol get the question as the call's result and
    /// repeat the call with the answer, so there <paramref name="issueToken"/> supplies a token bound to the request.
    /// </summary>
    internal static async Task<ElicitationOutcome> TryConfirmAsync(
        RequestContext<CallToolRequestParams>? context, string message, Func<string> issueToken, CancellationToken cancellationToken) {
        var server = context?.Server;
        if (!CanAsk(server)) {
            return ElicitationOutcome.Unsupported;
        }
        // IsMrtrSupported is also true for older clients, where a failed prompt would surface as a protocol error.
        if (string.CompareOrdinal(server!.NegotiatedProtocolVersion, SessionlessProtocol) >= 0) {
            return Answer(context) ?? throw new InputRequiredException(
                new Dictionary<string, InputRequest>(StringComparer.Ordinal) { [ConfirmKey] = InputRequest.ForElicitation(Prompt(message)) },
                issueToken());
        }
        try {
            return Read(await server.ElicitAsync(Prompt(message), cancellationToken).ConfigureAwait(false));
        } catch (Exception ex) when (ex is McpException or InvalidOperationException or NotSupportedException) {
            context!.Services?.GetService<ILogger<ElicitRequestParams>>()?.LogWarning(ex, "The MCP client couldn't be asked to confirm a write");
            return ElicitationOutcome.Failed;
        }
    }

    /// <summary>
    /// The person's answer when the client repeats a call that asked for one. An approval counts only with
    /// <see cref="ApprovalToken"/>, which ties it to the request they saw.
    /// </summary>
    private static ElicitationOutcome? Answer(RequestContext<CallToolRequestParams>? context) =>
        context?.Params?.InputResponses is { } responses && responses.TryGetValue(ConfirmKey, out var response)
        && ApprovalToken(context) is not null
            ? Read(response.Deserialize(InputResponse.ElicitResultJsonTypeInfo))
            : null;

    /// <summary>The token the client carried from the prompt back to this call; the model never sees it.</summary>
    internal static string? ApprovalToken(RequestContext<CallToolRequestParams>? context) =>
        context?.Params?.RequestState is { Length: > 0 } token ? token : null;

    private static ElicitationOutcome Read(ElicitResult? result) =>
        result is { IsAccepted: true } ? ElicitationOutcome.Confirmed : ElicitationOutcome.Declined;

    /// <summary>A prompt without fields: a checkbox left at "no" would turn a person's Accept into a refusal.</summary>
    private static ElicitRequestParams Prompt(string message) => new() {
        Message = message,
        RequestedSchema = new ElicitRequestParams.RequestSchema()
    };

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
