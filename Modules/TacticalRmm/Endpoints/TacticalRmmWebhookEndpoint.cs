using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TacticalRmmMcp.Modules.AlertWorker;
using TacticalRmmMcp.Modules.Common.Models;
using TacticalRmmMcp.Modules.Common.Security;
using TacticalRmmMcp.Modules.Mcp;
using TacticalRmmMcp.Modules.TacticalRmm.Caching;
using TacticalRmmMcp.Modules.TacticalRmm.Events;
using TacticalRmmMcp.Modules.Triggers;

namespace TacticalRmmMcp.Modules.TacticalRmm.Endpoints;

/// <summary>
/// Receives Tactical RMM alert webhooks (a URL action on an alert template, authenticated with Basic or Bearer),
/// queues them in the event inbox, routes them to triggers and evicts the cached reads they affect.
/// </summary>
internal static class TacticalRmmWebhookEndpoint {
    internal const string WebhookSecretEnv = "TRMM_WEBHOOK_SECRET";
    internal const string UsernameEnv = "TRMM_WEBHOOK_USERNAME";
    internal const string DefaultUsername = "tacticalrmm-mcp";
    internal const string RateLimitPolicy = "tacticalrmm-webhook";
    private const int MaxBodyBytes = 64 * 1024;
    internal const int MaxItemsPerDelivery = 50;
    internal const int MinSecretLength = 32;

    internal static bool IsEnabled => SecretEnv.IsSet(WebhookSecretEnv);

    internal static void MapTacticalRmmWebhook(this IEndpointRouteBuilder app) {
        if (!IsEnabled) {
            return;
        }
        if (SecretEnv.Get(WebhookSecretEnv)!.Length < MinSecretLength) {
            throw new InvalidOperationException(
                $"{WebhookSecretEnv} must be at least {MinSecretLength} characters (e.g. openssl rand -hex 24): the webhook is reachable by anyone who can reach this server.");
        }
        app.MapPost("/webhooks/tacticalrmm", HandleAsync)
            .RequireRateLimiting(RateLimitPolicy)
            .DisableAntiforgery();
    }

    private static async Task<IResult> HandleAsync(
        HttpContext http, TacticalRmmReadCache cache, TacticalRmmSettings config, ILoggerFactory loggerFactory,
        IEventInbox inbox, EventInboxMetrics metrics, McpToolsets toolsets,
        IMcpResourceNotifier resourceNotifier, TriggerEventRouter triggerRouter, TriggerOptions triggerOptions, AlertWorkerService alertWorker,
        AlertWorkerOptions alertWorkerOptions) {
        var logger = loggerFactory.CreateLogger(typeof(TacticalRmmWebhookEndpoint));
        if (!IsAuthorized(http.Request.Headers.Authorization.ToString())) {
            logger.LogWarning("Tactical RMM webhook rejected — bad credentials | ip={Ip}",
                LogValue.Clean(http.Connection.RemoteIpAddress?.ToString()));
            return Results.Unauthorized();
        }
        if (http.Request.ContentLength > MaxBodyBytes) {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        var body = await ReadBodyAsync(http.Request, http.RequestAborted).ConfigureAwait(false);
        if (body is null) {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        var tenant = TacticalRmmReadCache.TenantKey(config);
        if (ItemCount(body) > MaxItemsPerDelivery) {
            await cache.InvalidateAfterUntypedWriteAsync(tenant, sessionId: null, http.RequestAborted).ConfigureAwait(false);
            logger.LogWarning("Tactical RMM webhook over {Max} items — evicted tenant-wide, inbox skipped | ip={Ip}",
                MaxItemsPerDelivery, LogValue.Clean(http.Connection.RemoteIpAddress?.ToString()));
            return Results.NoContent();
        }
        var (records, tenantWide) = await EvictAsync(cache, tenant, body, http.RequestAborted).ConfigureAwait(false);
        logger.LogInformation("Tactical RMM webhook | records={Records} tenantWide={TenantWide}",
            records.Count == 0 ? "none" : string.Join(",", records), tenantWide);
        var deliveries = EventInboxDeliveries.Parse(body);
        IReadOnlyDictionary<string, string>? eventIds = null;
        if (toolsets.EnabledToolsets.Contains(McpToolsets.Events) || triggerOptions.Enabled || alertWorkerOptions.Enabled) {
            eventIds = await AppendToInboxAsync(inbox, metrics, logger, tenant, deliveries, http.RequestAborted).ConfigureAwait(false);
        }
        await NotifyResourcesAsync(resourceNotifier, deliveries, toolsets, http.RequestAborted).ConfigureAwait(false);
        await triggerRouter.RouteAsync(tenant, deliveries, eventIds, http.RequestAborted).ConfigureAwait(false);
        await alertWorker.EnqueueAsync(tenant, deliveries, eventIds, http.RequestAborted).ConfigureAwait(false);
        return Results.NoContent();
    }

    internal static Task<IReadOnlyDictionary<string, string>> AppendToInboxAsync(
        IEventInbox inbox, EventInboxMetrics metrics, ILogger logger, string tenant, byte[] body, CancellationToken cancellationToken) =>
        AppendToInboxAsync(inbox, metrics, logger, tenant, EventInboxDeliveries.Parse(body), cancellationToken);

    private static async Task<IReadOnlyDictionary<string, string>> AppendToInboxAsync(
        IEventInbox inbox, EventInboxMetrics metrics, ILogger logger, string tenant, List<InboxDelivery> deliveries,
        CancellationToken cancellationToken) {
        if (deliveries.Count == 0) {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
        try {
            var result = await inbox.AppendAsync(tenant, deliveries, cancellationToken).ConfigureAwait(false);
            metrics.Record(result);
            logger.EventsAppended(result.Added, result.Deduped, result.Trimmed);
            return result.EventIds;
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            metrics.Failure();
            logger.EventAppendFailed(ex.GetType().Name);
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    private static Task NotifyResourcesAsync(
        IMcpResourceNotifier notifier, List<InboxDelivery> deliveries, McpToolsets toolsets, CancellationToken cancellationToken) {
        if (deliveries.Count == 0) {
            return Task.CompletedTask;
        }
        var uris = new List<string>();
        if (toolsets.EnabledToolsets.Contains(McpToolsets.Events)) {
            uris.Add(TacticalRmmMcpResources.EventsInboxUri);
        }
        foreach (var d in deliveries) {
            if (d.AgentId is { } agentId) {
                uris.Add(TacticalRmmMcpResources.AgentUri(agentId));
            }
        }
        return uris.Count == 0 ? Task.CompletedTask : notifier.NotifyUpdatedAsync(uris, cancellationToken);
    }

    internal static async Task<(List<WebhookRecord> Records, bool TenantWide)> EvictAsync(
        TacticalRmmReadCache cache, string tenant, byte[] body, CancellationToken cancellationToken) {
        var records = TacticalRmmWebhookEvents.Parse(body);
        var tags = records.Select(r => r.Tags).OfType<IReadOnlyList<string>>().SelectMany(t => t).Distinct(StringComparer.Ordinal).ToList();
        var tenantWide = records.Count == 0 || records.Any(r => r.Tags is null);
        if (tags.Count > 0) {
            await cache.InvalidateAsync(tenant, tags, cancellationToken).ConfigureAwait(false);
        }
        if (tenantWide) {
            await cache.InvalidateAfterUntypedWriteAsync(tenant, sessionId: null, cancellationToken).ConfigureAwait(false);
        }
        return (records, tenantWide);
    }

    internal static bool IsAuthorized(string authorization) {
        var secret = SecretEnv.Get(WebhookSecretEnv);
        if (string.IsNullOrEmpty(secret) ||
            !AuthenticationHeaderValue.TryParse(authorization, out var header) ||
            string.IsNullOrEmpty(header.Parameter)) {
            return false;
        }
        if (string.Equals(header.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase)) {
            return SameSecret(header.Parameter, secret);
        }
        if (!string.Equals(header.Scheme, "Basic", StringComparison.OrdinalIgnoreCase)) {
            return false;
        }
        string decoded;
        try {
            decoded = Encoding.UTF8.GetString(Convert.FromBase64String(header.Parameter));
        } catch (FormatException) {
            return false;
        }
        var separator = decoded.IndexOf(':', StringComparison.Ordinal);
        if (separator < 0) {
            return false;
        }
        var username = AppSettings.Get(UsernameEnv) is { Length: > 0 } u ? u : DefaultUsername;
        var userMatches = SameSecret(decoded[..separator], username);
        var secretMatches = SameSecret(decoded[(separator + 1)..], secret);
        return userMatches && secretMatches;
    }

    internal static int ItemCount(byte[] body) {
        try {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.GetArrayLength() : 1;
        } catch (JsonException) {
            return 1;
        }
    }

    private static async Task<byte[]?> ReadBodyAsync(HttpRequest request, CancellationToken cancellationToken) {
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0) {
            if (buffer.Length + read > MaxBodyBytes) {
                return null;
            }
            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }
        return buffer.ToArray();
    }

    private static bool SameSecret(string presented, string expected) =>
        CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(presented)), SHA256.HashData(Encoding.UTF8.GetBytes(expected)));
}
