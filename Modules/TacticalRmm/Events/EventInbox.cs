using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace TacticalRmmMcp.Modules.TacticalRmm.Events;

internal enum EventStatus {
    New,
    Claimed,
    Completed
}

/// <summary>What a webhook delivery says changed: ids and alert classification only, never the alert message.</summary>
internal sealed record InboxDelivery(
    string DedupeKey,
    string? DeliveryId,
    string? Event,
    string RecordType,
    int? RecordId,
    string? AgentId,
    string? Severity,
    string? AlertType,
    DateTimeOffset? Timestamp);

internal sealed record EventEntry {
    public required string Id { get; init; }
    public string? DeliveryId { get; init; }
    public string? Event { get; init; }
    public required string RecordType { get; init; }
    public int? RecordId { get; init; }
    public string? AgentId { get; init; }
    public string? Severity { get; init; }
    public string? AlertType { get; init; }
    public DateTimeOffset? Timestamp { get; init; }
    public DateTimeOffset ReceivedAt { get; init; }
    public EventStatus Status { get; init; }
    public string? ClaimedBy { get; init; }
    public DateTimeOffset? ClaimedAt { get; init; }
    public string? CompletedBy { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public string? Note { get; init; }

    internal static EventEntry From(string id, InboxDelivery delivery, DateTimeOffset receivedAt) => new() {
        Id = id,
        DeliveryId = delivery.DeliveryId,
        Event = delivery.Event,
        RecordType = delivery.RecordType,
        RecordId = delivery.RecordId,
        AgentId = delivery.AgentId,
        Severity = delivery.Severity,
        AlertType = delivery.AlertType,
        Timestamp = delivery.Timestamp,
        ReceivedAt = receivedAt,
        Status = EventStatus.New
    };

    internal bool ClaimExpired(DateTimeOffset now, TimeSpan timeout) =>
        Status == EventStatus.Claimed && ClaimedAt is { } at && at + timeout <= now;

    /// <summary>The entry as callers see it: an expired claim is new again.</summary>
    internal EventEntry Effective(DateTimeOffset now, TimeSpan timeout) =>
        ClaimExpired(now, timeout) ? this with { Status = EventStatus.New, ClaimedBy = null, ClaimedAt = null } : this;
}

/// <summary>An inbox page request. Visible is applied before Limit, so events the caller can't see never fill a page.</summary>
internal sealed record EventQuery(
    DateTimeOffset? Since, string? RecordType, IReadOnlySet<EventStatus> Statuses, int Limit, Func<EventEntry, bool>? Visible = null);

internal sealed record EventPage(IReadOnlyList<EventEntry> Entries, bool MoreAvailable);

internal sealed record EventAppendResult(int Added, int Deduped, int Trimmed) {
    /// <summary>The id of each entry this append added, by its delivery's dedupe key.</summary>
    public IReadOnlyDictionary<string, string> EventIds { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
}

internal enum EventChangeOutcome {
    Done,
    NotFound,
    ClaimedByOther,
    AlreadyCompleted
}

internal sealed record EventChangeResult(EventChangeOutcome Outcome, EventEntry? Entry);

/// <summary>
/// Alert webhook deliveries kept as a work queue of "look at this alert" signals, scoped per Tactical RMM server.
/// Claims and completions change only this inbox, never Tactical RMM.
/// </summary>
internal interface IEventInbox {
    Task<EventAppendResult> AppendAsync(string tenant, IReadOnlyList<InboxDelivery> deliveries, CancellationToken cancellationToken);

    Task<EventPage> ListAsync(string tenant, EventQuery query, CancellationToken cancellationToken);

    Task<EventChangeResult> ClaimAsync(string tenant, string id, string caller, CancellationToken cancellationToken);

    Task<EventChangeResult> CompleteAsync(string tenant, string id, string caller, string? note, CancellationToken cancellationToken);

    Task<EventEntry?> GetAsync(string tenant, string id, CancellationToken cancellationToken);
}

internal static partial class EventIds {
    internal const string Prefix = "ev_";

    internal static string New() => Prefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));

    internal static bool IsValid(string? id) => id is not null && IdPattern().IsMatch(id);

    [GeneratedRegex("^ev_[0-9a-f]{16}$", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();
}
