using System.Text.Json;

namespace TacticalRmmMcp.Modules.AlertWorker;

internal abstract record AlertMessage;

internal sealed record AlertUserText(string Text) : AlertMessage;

internal sealed record AlertAssistantTurn(string? Text, IReadOnlyList<AlertToolCall> ToolCalls) : AlertMessage;

internal sealed record AlertToolResults(IReadOnlyList<AlertToolResult> Results) : AlertMessage;

internal sealed record AlertToolCall(string Id, string Name, JsonElement Arguments);

internal sealed record AlertToolResult(string ToolCallId, string Content, bool IsError);

/// <summary>A tool offered to the model; Parameters is a JSON Schema object.</summary>
internal sealed record AlertToolSpec(string Name, string Description, JsonElement Parameters);

internal sealed record AlertModelRequest(
    string Model, int MaxTokens, string System, IReadOnlyList<AlertToolSpec> Tools, IReadOnlyList<AlertMessage> Messages);

internal enum AlertStop {
    Done,
    ToolUse,
    Truncated,
    Refused
}

internal sealed record AlertModelResponse(AlertStop Stop, string? Text, IReadOnlyList<AlertToolCall> ToolCalls, long InputTokens, long OutputTokens);

/// <summary>One model call: the provider's wire format stays inside the implementation.</summary>
internal interface IAlertModelClient {
    Task<AlertModelResponse> CreateAsync(AlertModelRequest request, CancellationToken cancellationToken);
}

internal sealed class AlertModelException : Exception {
    public AlertModelException() { }

    public AlertModelException(string message) : base(message) { }

    public AlertModelException(string message, Exception innerException) : base(message, innerException) { }
}
