namespace TacticalRmmMcp.Modules.TacticalRmm.Caching;

internal static partial class TacticalRmmCacheLog {
    [LoggerMessage(EventId = 1400, Level = LogLevel.Information, Message = "Tactical RMM read cache | mode={Mode} tiers={Tiers} webhookCoveredReads={WebhookCoveredReads} maxEntryBytes={MaxEntryBytes} memoryLimitBytes={MemoryLimitBytes}")]
    public static partial void CacheConfigured(this ILogger logger, string mode, string tiers, string webhookCoveredReads, long maxEntryBytes, long memoryLimitBytes);

    [LoggerMessage(EventId = 1401, Level = LogLevel.Warning, Message = "Tactical RMM read cache generations unreadable; serving uncached | error={Error}")]
    public static partial void CacheGenerationReadFailed(this ILogger logger, string error);

    [LoggerMessage(EventId = 1402, Level = LogLevel.Warning, Message = "Tactical RMM read cache invalidation failed; affected entries expire by TTL | error={Error}")]
    public static partial void CacheInvalidationFailed(this ILogger logger, string error);

    [LoggerMessage(EventId = 1403, Level = LogLevel.Warning, Message = "Tactical RMM read cache backend {Operation} failed | error={Error}")]
    public static partial void CacheBackendFailed(this ILogger logger, string operation, string error);

    [LoggerMessage(EventId = 1404, Level = LogLevel.Warning, Message = "Tactical RMM read not cached: {Operation} is {Size} bytes, over the {Limit}-byte entry limit; raise {Setting} to cache it")]
    public static partial void CacheEntryTooLarge(this ILogger logger, string operation, long size, long limit, string setting);
}
