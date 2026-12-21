using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TacticalRmmMcp.Modules.AlertWorker;

/// <summary>The Anthropic Messages wire format with tool use.</summary>
internal sealed class AnthropicModelClient(HttpClient http, AlertWorkerOptions options) : IAlertModelClient {
    // https://docs.anthropic.com/en/api/versioning
    private const string ApiVersion = "2023-06-01";

    public async Task<AlertModelResponse> CreateAsync(AlertModelRequest request, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(request);
        var body = new JsonObject {
            ["model"] = request.Model,
            ["max_tokens"] = request.MaxTokens,
            ["system"] = request.System,
            ["messages"] = new JsonArray([.. request.Messages.Select(ToMessage).OfType<JsonNode>()])
        };
        if (request.Tools.Count > 0) {
            body["tools"] = new JsonArray([.. request.Tools.Select(t => (JsonNode)new JsonObject {
                ["name"] = t.Name,
                ["description"] = t.Description,
                ["input_schema"] = JsonNode.Parse(t.Parameters.GetRawText())
            })]);
        }
        using var message = new HttpRequestMessage(HttpMethod.Post, OpenAiCompatibleModelClient.Endpoint(options.BaseUrl, "v1/messages")) {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };
        message.Headers.TryAddWithoutValidation("anthropic-version", ApiVersion);
        if (options.ApiKey is { Length: > 0 } key) {
            message.Headers.TryAddWithoutValidation(options.ApiKeyHeader ?? "x-api-key", key);
        }
        using var response = await http.SendAsync(message, cancellationToken).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) {
            throw new AlertModelException(string.Create(CultureInfo.InvariantCulture, $"model provider returned HTTP {(int)response.StatusCode}"));
        }
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        var blocks = root.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.Array ? c.EnumerateArray().ToList() : [];
        var calls = blocks
            .Where(b => Str(b, "type") == "tool_use")
            .Select(b => new AlertToolCall(Str(b, "id") ?? "", Str(b, "name") ?? "",
                b.TryGetProperty("input", out var input) ? input.Clone() : JsonElement.Parse("{}")))
            .ToList();
        var said = string.Join("\n", blocks.Where(b => Str(b, "type") == "text").Select(b => Str(b, "text")).OfType<string>());
        var usage = root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object ? u : default;
        return new AlertModelResponse(
            calls.Count > 0 ? AlertStop.ToolUse : Str(root, "stop_reason") switch {
                "max_tokens" => AlertStop.Truncated,
                "refusal" => AlertStop.Refused,
                _ => AlertStop.Done
            },
            said.Length == 0 ? null : said,
            calls,
            Tokens(usage, "input_tokens"),
            Tokens(usage, "output_tokens"));
    }

    private static JsonNode? ToMessage(AlertMessage message) => message switch {
        AlertUserText user => new JsonObject { ["role"] = "user", ["content"] = user.Text },
        AlertAssistantTurn assistant => new JsonObject {
            ["role"] = "assistant",
            ["content"] = new JsonArray([
                .. assistant.Text is { Length: > 0 } t ? [(JsonNode)new JsonObject { ["type"] = "text", ["text"] = t }] : Array.Empty<JsonNode>(),
                .. assistant.ToolCalls.Select(call => (JsonNode)new JsonObject {
                    ["type"] = "tool_use",
                    ["id"] = call.Id,
                    ["name"] = call.Name,
                    ["input"] = JsonNode.Parse(call.Arguments.GetRawText())
                })
            ])
        },
        AlertToolResults results => new JsonObject {
            ["role"] = "user",
            ["content"] = new JsonArray([.. results.Results.Select(r => (JsonNode)new JsonObject {
                ["type"] = "tool_result",
                ["tool_use_id"] = r.ToolCallId,
                ["content"] = r.Content,
                ["is_error"] = r.IsError
            })])
        },
        _ => null
    };

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long Tokens(JsonElement usage, string name) =>
        usage.ValueKind == JsonValueKind.Object && usage.TryGetProperty(name, out var v) && v.TryGetInt64(out var n) ? n : 0;
}
