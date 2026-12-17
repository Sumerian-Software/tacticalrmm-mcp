using System.Globalization;
using TacticalRmmMcp.Modules.TacticalRmm.Endpoints;

namespace TacticalRmmMcp.Modules.TacticalRmm.Caching;

internal enum TacticalRmmCacheMode {
    Off,
    Memory,
    Redis
}

internal enum TacticalRmmCacheTier {
    Reference,
    Entity,
    List,
    Sql
}

internal sealed class TacticalRmmCacheOptions {
    internal const string ModeEnv = "TRMM_CACHE";
    internal const string TiersEnv = "TRMM_CACHE_TIERS";
    internal const string MaxEntryBytesEnv = "TRMM_CACHE_MAX_ENTRY_BYTES";
    internal const string MemoryLimitMbEnv = "TRMM_CACHE_MEMORY_LIMIT_MB";
    internal const string WebhookTtlEnv = "TRMM_CACHE_WEBHOOK_TTL_SECONDS";
    private const int DefaultWebhookTtlSeconds = 900;

    private static readonly Dictionary<TacticalRmmCacheTier, int> DefaultTtlSeconds = new() {
        [TacticalRmmCacheTier.Reference] = 900,
        [TacticalRmmCacheTier.Entity] = 60,
        [TacticalRmmCacheTier.List] = 30,
        [TacticalRmmCacheTier.Sql] = 60
    };

    public TacticalRmmCacheMode Mode { get; init; } = TacticalRmmCacheMode.Memory;
    public IReadOnlySet<TacticalRmmCacheTier> Tiers { get; init; } = new HashSet<TacticalRmmCacheTier> { TacticalRmmCacheTier.Reference, TacticalRmmCacheTier.List };
    public IReadOnlyDictionary<TacticalRmmCacheTier, TimeSpan> Ttls { get; init; } =
        DefaultTtlSeconds.ToDictionary(kv => kv.Key, kv => TimeSpan.FromSeconds(kv.Value));
    public long MaxEntryBytes { get; init; } = 4L * 1024 * 1024;
    public long MemoryLimitBytes { get; init; } = 256L * 1024 * 1024;
    public bool WebhookEnabled { get; init; }
    public TimeSpan WebhookTtl { get; init; } = TimeSpan.FromSeconds(DefaultWebhookTtlSeconds);

    public bool CachesWebhookCoveredReads => Mode != TacticalRmmCacheMode.Off && WebhookEnabled && WebhookTtl > TimeSpan.Zero;

    public bool IsEnabled => Mode != TacticalRmmCacheMode.Off && (Tiers.Count > 0 || CachesWebhookCoveredReads);

    /// <summary>How long a read is cached, or null when it isn't.</summary>
    internal TimeSpan? EntryTtl(TacticalRmmCacheTier tier, bool webhookCovered) {
        if (webhookCovered && CachesWebhookCoveredReads) {
            // Each delivery reaches one replica, whose in-process eviction the others never see, so
            // memory mode keeps tier TTLs to bound cross-replica staleness.
            var ttl = Mode == TacticalRmmCacheMode.Redis ? WebhookTtl : Ttls[tier];
            return ttl > TimeSpan.Zero ? ttl : null;
        }
        return Mode != TacticalRmmCacheMode.Off && Tiers.Contains(tier) ? Ttls[tier] : null;
    }

    public static TacticalRmmCacheOptions Off { get; } = new() { Mode = TacticalRmmCacheMode.Off };

    internal static string TtlEnv(TacticalRmmCacheTier tier) =>
        $"TRMM_CACHE_{tier.ToString().ToUpperInvariant()}_TTL_SECONDS";

    public static TacticalRmmCacheOptions FromConfiguration(IConfiguration configuration) {
        ArgumentNullException.ThrowIfNull(configuration);

        var mode = (configuration[ModeEnv] ?? "memory").Trim().ToLowerInvariant() switch {
            "off" => TacticalRmmCacheMode.Off,
            "memory" or "" => TacticalRmmCacheMode.Memory,
            "redis" => TacticalRmmCacheMode.Redis,
            var other => throw new InvalidOperationException(
                $"Unknown {ModeEnv} '{other}'. Supported values: off, memory, redis.")
        };

        var ttls = new Dictionary<TacticalRmmCacheTier, TimeSpan>();
        foreach (var (tier, fallback) in DefaultTtlSeconds) {
            ttls[tier] = TimeSpan.FromSeconds(ReadInt(configuration, TtlEnv(tier), fallback, min: 0));
        }

        var tiers = new HashSet<TacticalRmmCacheTier>();
        foreach (var name in (configuration[TiersEnv] ?? "reference,list")
                     .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
            if (string.Equals(name, "none", StringComparison.OrdinalIgnoreCase)) {
                continue;
            }
            if (!Enum.TryParse<TacticalRmmCacheTier>(name, ignoreCase: true, out var tier) || int.TryParse(name, out _)) {
                throw new InvalidOperationException(
                    $"Unknown tier '{name}' in {TiersEnv}. Supported values: reference, entity, list, sql, none.");
            }
            if (ttls[tier] > TimeSpan.Zero) {
                tiers.Add(tier);
            }
        }

        return new TacticalRmmCacheOptions {
            Mode = mode,
            Tiers = tiers,
            Ttls = ttls,
            MaxEntryBytes = ReadInt(configuration, MaxEntryBytesEnv, 4 * 1024 * 1024, min: 1),
            MemoryLimitBytes = ReadInt(configuration, MemoryLimitMbEnv, 256, min: 1) * 1024L * 1024L,
            WebhookEnabled = TacticalRmmWebhookEndpoint.IsEnabled,
            WebhookTtl = TimeSpan.FromSeconds(ReadInt(configuration, WebhookTtlEnv, DefaultWebhookTtlSeconds, min: 0))
        };
    }

    private static int ReadInt(IConfiguration configuration, string name, int fallback, int min) {
        var raw = configuration[name];
        if (string.IsNullOrWhiteSpace(raw)) {
            return fallback;
        }
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value < min) {
            throw new InvalidOperationException($"{name} must be an integer >= {min}.");
        }
        return value;
    }
}
