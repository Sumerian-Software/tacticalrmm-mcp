using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using TacticalRmmMcp.Modules.Authentication.Services;
using TacticalRmmMcp.Modules.TacticalRmm.Events;
using TacticalRmmMcp.Modules.TacticalRmm.Services;
using TacticalRmmMcp.Modules.Triggers;

namespace TacticalRmmMcp.Modules.AlertWorker;

internal sealed record AlertWorkerJob(string Tenant, AlertWorkerRule Rule, InboxDelivery Delivery, string? EventId);

/// <summary>
/// Queues alert deliveries that match a rule and investigates them one at a time. Fail-open: nothing here ever rejects or
/// delays a Tactical RMM webhook delivery.
/// </summary>
internal sealed class AlertWorkerService(
    AlertWorkerOptions options,
    AlertWorkerAgent agent,
    ITokenStore tokenStore,
    ITriggerDedupeStore dedupe,
    IAlertRunBudget budget,
    Func<string, CancellationToken, Task<IAlertToolHost>> connect,
    TimeProvider clock,
    ILogger<AlertWorkerService> logger) : BackgroundService {
    internal const int QueueCapacity = 64;
    private static readonly TimeSpan SessionLifetime = TimeSpan.FromMinutes(30);

    private readonly Channel<AlertWorkerJob> _queue = System.Threading.Channels.Channel.CreateBounded<AlertWorkerJob>(new BoundedChannelOptions(QueueCapacity) {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true
    });

    internal async Task<int> EnqueueAsync(
        string tenant, IReadOnlyList<InboxDelivery> deliveries, IReadOnlyDictionary<string, string>? eventIds, CancellationToken cancellationToken) {
        if (!options.Enabled || deliveries.Count == 0) {
            return 0;
        }
        var queued = 0;
        try {
            foreach (var delivery in deliveries) {
                foreach (var rule in options.Rules.Where(r => r.Matches(delivery))) {
                    if (!await dedupe.TryClaimAsync(tenant, "alert-worker:" + rule.Name, "evt:" + delivery.DedupeKey, EventInboxOptions.DedupeWindow,
                            cancellationToken).ConfigureAwait(false)) {
                        continue;
                    }
                    var eventId = eventIds is not null && eventIds.TryGetValue(delivery.DedupeKey, out var id) ? id : null;
                    if (_queue.Writer.TryWrite(new AlertWorkerJob(tenant, rule, delivery, eventId))) {
                        queued++;
                    } else {
                        logger.LogWarning("Alert worker queue full; skipped | rule={Rule} alert={Alert}", rule.Name, delivery.RecordId);
                    }
                }
            }
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            logger.LogWarning("Alert worker couldn't queue deliveries | error={Error}", ex.GetType().Name);
        }
        return queued;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        if (!options.Enabled) {
            return;
        }
        logger.LogInformation("Alert worker started | rules={Rules} provider={Provider} model={Model} maxRunsPerDay={Max}",
            options.Rules.Count(r => r.Enabled), options.Provider, options.Model, options.MaxRunsPerDay);
        try {
            await foreach (var job in _queue.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false)) {
                await RunAsync(job, stoppingToken).ConfigureAwait(false);
            }
        } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
            return;
        }
    }

    internal async Task<AlertRunResult?> RunAsync(AlertWorkerJob job, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(job);
        var now = clock.GetUtcNow();
        if (!await budget.TryConsumeAsync(job.Tenant, DateOnly.FromDateTime(now.UtcDateTime), options.MaxRunsPerDay, cancellationToken).ConfigureAwait(false)) {
            logger.LogWarning("Alert worker daily run limit reached; skipped | rule={Rule} alert={Alert} max={Max}",
                job.Rule.Name, job.Delivery.RecordId, options.MaxRunsPerDay);
            return null;
        }
        var session = await tokenStore.CreateSessionAsync(TacticalRmmCredential.ApiKey(options.TacticalRmmApiKey), "",
            (now + SessionLifetime).ToUnixTimeMilliseconds(), "alert-worker", clientId: AlertWorkerOptions.ClientId).ConfigureAwait(false);
        try {
            var tools = await connect(session.AccessToken, cancellationToken).ConfigureAwait(false);
            await using var _ = tools.ConfigureAwait(false);
            var result = await agent.RunAsync(job.Rule, job.Delivery, job.EventId, tools, cancellationToken).ConfigureAwait(false);
            logger.LogInformation(
                "Alert worker run | rule={Rule} alert={Alert} outcome={Outcome} proposal={Proposal} turns={Turns} tokens={Tokens}",
                job.Rule.Name, job.Delivery.RecordId, result.Outcome, result.ProposalCode ?? "none", result.Turns, result.InputTokens + result.OutputTokens);
            if (job.Rule.AddNote && job.Delivery.AgentId is { } agentId) {
                await AddNoteAsync(tools, job, agentId, result, cancellationToken).ConfigureAwait(false);
            }
            return result;
        } catch (Exception ex) when (ex is HttpRequestException or ModelContextProtocol.McpException or InvalidOperationException) {
            logger.LogWarning("Alert worker run failed | rule={Rule} alert={Alert} error={Error}", job.Rule.Name, job.Delivery.RecordId, ex.GetType().Name);
            return null;
        } finally {
            await tokenStore.InvalidateSessionAsync(session.SessionId).ConfigureAwait(false);
        }
    }

    private async Task AddNoteAsync(IAlertToolHost tools, AlertWorkerJob job, string agentId, AlertRunResult result, CancellationToken cancellationToken) {
        var alert = job.Delivery.RecordId is { } id ? " on alert " + id.ToString(CultureInfo.InvariantCulture) : "";
        var proposal = result.ProposalCode is { } code ? $" Proposed {code} for a technician to approve." : "";
        var summary = result.Summary is { Length: > 0 } s ? s.Trim() : $"No summary ({result.Outcome}).";
        var note = $"Alert worker (rule {job.Rule.Name}){alert}: {(summary.Length > 1500 ? summary[..1500] + "…" : summary)}{proposal}";
        var (content, isError) = await tools.CallAsync("trmm_add_agent_note",
            JsonSerializer.SerializeToElement(new { agent_id = agentId, note }), cancellationToken).ConfigureAwait(false);
        if (isError) {
            logger.LogWarning("Alert worker couldn't add its note | rule={Rule} agent={Agent} detail={Detail}", job.Rule.Name, agentId,
                content.Length > 200 ? content[..200] : content);
        }
    }
}
