using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TacticalRmmMcp.Modules.AlertWorker;

/// <summary>
/// The OpenAI chat completions wire format with tool calls, which OpenAI, Azure OpenAI, Ollama, vLLM, LiteLLM, OpenRouter
/// and Gemini's OpenAI-compatible endpoint all accept.
/// </summary>
internal sealed class OpenAiCompatibleModelClient(HttpClient http, AlertWorkerOptions options) : IAlertModelClient {
    public async Task<AlertModelResponse> CreateAsync(AlertModelRequest request, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(request);
        var body = new JsonObject {
            ["model"] = request.Model,
            ["max_tokens"] = request.MaxTokens,
            ["messages"] = new JsonArray([new JsonObject { ["role"] = "system", ["content"] = request.System }, .. request.Messages.SelectMany(ToMessages)])
        };
        if (request.Tools.Count > 0) {
            body["tools"] = new JsonArray([.. request.Tools.Select(t => (JsonNode)new JsonObject {
                ["type"] = "function",
                ["function"] = new JsonObject {
                    ["name"] = t.Name,
                    ["description"] = t.Description,
                    ["parameters"] = JsonNode.Parse(t.Parameters.GetRawText())
                }
            })]);
        }
        using var message = new HttpRequestMessage(HttpMethod.Post, Endpoint(options.BaseUrl, "chat/completions")) {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };
        if (options.ApiKey is { Length: > 0 } key) {
            if (options.ApiKeyHeader is { } header) {
                message.Headers.TryAddWithoutValidation(header, key);
            } else {
                message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            }
        }
        using var response = await http.SendAsync(message, cancellationToken).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) {
            throw new AlertModelException(string.Create(CultureInfo.InvariantCulture, $"model provider returned HTTP {(int)response.StatusCode}"));
        }
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0) {
            throw new AlertModelException("model provider returned no choices");
        }
        var choice = choices[0];
        var reply = choice.GetProperty("message");
        var calls = reply.TryGetProperty("tool_calls", out var raw) && raw.ValueKind == JsonValueKind.Array
            ? raw.EnumerateArray().Select(ToCall).ToList()
            : [];
        var finish = choice.TryGetProperty("finish_reason", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null;
        var usage = root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object ? u : default;
        return new AlertModelResponse(
            calls.Count > 0 ? AlertStop.ToolUse : finish switch {
                "length" => AlertStop.Truncated,
                "content_filter" => AlertStop.Refused,
                _ => AlertStop.Done
            },
            reply.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String ? content.GetString() : null,
            calls,
            Tokens(usage, "prompt_tokens"),
            Tokens(usage, "completion_tokens"));
    }

    internal static Uri Endpoint(Uri baseUrl, string path) {
        var builder = new UriBuilder(baseUrl);
        builder.Path = builder.Path.TrimEnd('/') + "/" + path;
        return builder.Uri;
    }

    private static IEnumerable<JsonNode> ToMessages(AlertMessage message) => message switch {
        AlertUserText user => [new JsonObject { ["role"] = "user", ["content"] = user.Text }],
        AlertAssistantTurn assistant => [AssistantMessage(assistant)],
        AlertToolResults results => results.Results.Select(r => (JsonNode)new JsonObject {
            ["role"] = "tool",
            ["tool_call_id"] = r.ToolCallId,
            ["content"] = r.Content
        }),
        _ => []
    };

    private static JsonObject AssistantMessage(AlertAssistantTurn turn) {
        var node = new JsonObject { ["role"] = "assistant", ["content"] = turn.Text };
        if (turn.ToolCalls.Count > 0) {
            node["tool_calls"] = new JsonArray([.. turn.ToolCalls.Select(c => (JsonNode)new JsonObject {
                ["id"] = c.Id,
                ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = c.Name, ["arguments"] = c.Arguments.GetRawText() }
            })]);
        }
        return node;
    }

    private static AlertToolCall ToCall(JsonElement call) {
        var function = call.GetProperty("function");
        var rawArguments = function.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
        JsonElement arguments;
        try {
            arguments = JsonElement.Parse(string.IsNullOrWhiteSpace(rawArguments) ? "{}" : rawArguments);
        } catch (JsonException) {
            arguments = JsonElement.Parse("{}");
        }
        return new AlertToolCall(call.GetProperty("id").GetString() ?? "", function.GetProperty("name").GetString() ?? "", arguments);
    }

    private static long Tokens(JsonElement usage, string name) =>
        usage.ValueKind == JsonValueKind.Object && usage.TryGetProperty(name, out var v) && v.TryGetInt64(out var n) ? n : 0;
}
