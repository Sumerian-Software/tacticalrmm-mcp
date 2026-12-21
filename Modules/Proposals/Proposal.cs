using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace TacticalRmmMcp.Modules.Proposals;

[JsonConverter(typeof(JsonStringEnumConverter<ProposalStatus>))]
internal enum ProposalStatus {
    [JsonStringEnumMemberName("pending")] Pending,
    [JsonStringEnumMemberName("executing")] Executing,
    [JsonStringEnumMemberName("executed")] Executed,
    [JsonStringEnumMemberName("failed")] Failed,
    [JsonStringEnumMemberName("rejected")] Rejected,
    [JsonStringEnumMemberName("expired")] Expired
}

/// <summary>A write someone proposed, which runs once when a person approves it, as that person.</summary>
internal sealed record Proposal {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("code")] public required string Code { get; init; }
    [JsonPropertyName("tool")] public required string Tool { get; init; }
    /// <summary>The tool's arguments as canonical JSON: known names only, in a fixed order.</summary>
    [JsonPropertyName("arguments")] public required string Arguments { get; init; }
    [JsonPropertyName("summary")] public required string Summary { get; init; }
    [JsonPropertyName("reason")] public required string Reason { get; init; }
    [JsonPropertyName("agent_id")] public string? AgentId { get; init; }
    [JsonPropertyName("proposed_by")] public required string ProposedBy { get; init; }
    [JsonPropertyName("created_at")] public DateTimeOffset CreatedAt { get; init; }
    [JsonPropertyName("expires_at")] public DateTimeOffset ExpiresAt { get; init; }
    [JsonPropertyName("status")] public ProposalStatus Status { get; init; }
    [JsonPropertyName("content_hash")] public required string ContentHash { get; init; }
    [JsonPropertyName("decided_by")] public string? DecidedBy { get; init; }
    [JsonPropertyName("decided_at")] public DateTimeOffset? DecidedAt { get; init; }
    [JsonPropertyName("detail")] public string? Detail { get; init; }

    public Proposal Effective(DateTimeOffset now) =>
        Status == ProposalStatus.Pending && now >= ExpiresAt ? this with { Status = ProposalStatus.Expired } : this;

    public static string Hash(string tool, string arguments, string reason) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[] { tool, arguments, reason }))));

    public string ComputeHash() => Hash(Tool, Arguments, Reason);
}

internal static partial class ProposalIds {
    private const string CodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    internal static string NewId() => "tp_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));

    internal static string NewCode() =>
        "TP-" + new string([.. Enumerable.Range(0, 6).Select(_ => CodeAlphabet[RandomNumberGenerator.GetInt32(CodeAlphabet.Length)])]);

    internal static bool IsId(string? value) => value is not null && IdPattern().IsMatch(value);

    internal static bool IsCode(string? value) => value is not null && CodePattern().IsMatch(value);

    [GeneratedRegex("^tp_[0-9a-f]{16}$", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();

    [GeneratedRegex("^TP-[A-HJ-NP-Z2-9]{6}$", RegexOptions.CultureInvariant)]
    private static partial Regex CodePattern();
}

internal enum TransitionOutcome {
    Done,
    NotFound,
    WrongState,
    Expired,
    HashMismatch
}

internal sealed record ProposalTransition(TransitionOutcome Outcome, Proposal? Proposal);

/// <summary>A page request. Visible is applied before Limit, so proposals the caller can't see never fill a page.</summary>
internal sealed record ProposalQuery(IReadOnlySet<ProposalStatus> Statuses, int Limit, Func<Proposal, bool>? Visible = null);

internal interface IProposalStore {
    /// <summary>Stores the proposal; false when the tenant already has the maximum number pending.</summary>
    Task<bool> CreateAsync(string tenant, Proposal proposal, CancellationToken cancellationToken);

    Task<Proposal?> GetAsync(string tenant, string idOrCode, CancellationToken cancellationToken);

    /// <summary>Newest first, with expiry applied.</summary>
    Task<IReadOnlyList<Proposal>> ListAsync(string tenant, ProposalQuery query, CancellationToken cancellationToken);

    /// <summary>
    /// Moves a proposal from <paramref name="from"/> to <paramref name="to"/>, atomically across replicas. A pending proposal
    /// past its expiry becomes expired instead and reports <see cref="TransitionOutcome.Expired"/>.
    /// </summary>
    Task<ProposalTransition> TransitionAsync(
        string tenant, string id, ProposalStatus from, ProposalStatus to, string by, string? detail, string? expectedHash,
        CancellationToken cancellationToken);
}

internal static class ProposalJson {
    internal static readonly JsonSerializerOptions Options = new() {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}
