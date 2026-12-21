using System.Text.Json.Nodes;
using TacticalRmmMcp.Modules.TacticalRmm.Services;

namespace TacticalRmmMcp.Modules.Mcp;

/// <summary>
/// A validated Tactical RMM write: what it calls, a summary a person can approve, and how to run it. Tools build one from
/// their arguments; proposals rebuild it from stored arguments when someone approves.
/// </summary>
internal sealed record WritePlan(string Method, string Path, string? AgentId, string Summary) {
    public object? Body { get; init; }

    public TimeSpan? RequestTimeout { get; init; }

    public Func<TacticalRmmClient, CancellationToken, Task<JsonObject>>? ReadBack { get; init; }

    /// <summary>Set by writes that need more than one call; otherwise the method, path and body are sent as is.</summary>
    public Func<TacticalRmmClient, CancellationToken, Task<string>>? Execute { get; init; }
}
