using TacticalRmmMcp.Modules.Common.Models;
using TacticalRmmMcp.Modules.TacticalRmm.Events;

namespace TacticalRmmMcp.Modules.Triggers;

/// <summary>
/// Routes Tactical RMM alert webhook deliveries to matching outbound CloudEvents triggers.
/// Always fail-open so a trigger failure never rejects or retries a Tactical RMM webhook delivery.
/// </summary>
internal sealed class TriggerEventRouter(
    AppConfig appConfig,
    TriggerOptions options,
    TriggerDispatcher dispatcher,
    ITriggerDedupeStore dedupeStore,
    TriggerMetrics metrics,
    TimeProvider clock,
    ILogger<TriggerEventRouter> logger) {
    private static readonly TimeSpan DeliveryDedupeTtl = EventInboxOptions.DedupeWindow;

    internal async Task<int> RouteAsync(
        string tenant, IReadOnlyList<InboxDelivery> deliveries, IReadOnlyDictionary<string, string>? eventIds, CancellationToken cancellationToken) {
        if (!options.HasEnabledEvents || deliveries.Count == 0) {
            return 0;
        }
        try {
            var enabled = options.Triggers.Where(t => t.Enabled && t.Kind == TriggerKind.Event).ToList();
            var matched = 0;

            foreach (var delivery in deliveries) {
                var candidates = enabled.Where(t => MatchesDelivery(t, delivery)).ToList();
                foreach (var trigger in candidates) {
                    if (!trigger.Conditions.Matches(delivery)) {
                        continue;
                    }

                    var claimed = await dedupeStore.TryClaimAsync(
                        tenant, trigger.Name, "evt:" + delivery.DedupeKey, DeliveryDedupeTtl, cancellationToken)
                        .ConfigureAwait(false);
                    if (!claimed) {
                        continue;
                    }

                    var (cloudEventId, jsonBody) = TriggerCloudEvent.BuildForEvent(
                        appConfig, tenant, trigger, delivery, clock.GetUtcNow(),
                        eventId: eventIds is not null && eventIds.TryGetValue(delivery.DedupeKey, out var eventId) ? eventId : null);
                    metrics.RecordMatched();
                    dispatcher.Enqueue(new TriggerDispatchJob(trigger, cloudEventId, jsonBody));
                    matched++;
                }
            }
            return matched;
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            logger.TriggerRoutingFailed(ex.GetType().Name);
            return 0;
        }
    }

    private static bool MatchesDelivery(TriggerDefinition trigger, InboxDelivery delivery) {
        if (trigger.RecordTypes is { } types && !types.Contains(delivery.RecordType)) {
            return false;
        }
        if (trigger.Events is { } events && (delivery.Event is not { } name || !events.Contains(name))) {
            return false;
        }
        return true;
    }
}
