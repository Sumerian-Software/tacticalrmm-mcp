using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using StackExchange.Redis;

namespace TacticalRmmMcp.Modules.AlertWorker;

/// <summary>Caps model runs per UTC day, across replicas when Redis is configured.</summary>
internal interface IAlertRunBudget {
    Task<bool> TryConsumeAsync(string tenant, DateOnly day, int max, CancellationToken cancellationToken);
}

internal sealed class MemoryAlertRunBudget : IAlertRunBudget {
    private readonly ConcurrentDictionary<string, int> _counts = new(StringComparer.Ordinal);

    public Task<bool> TryConsumeAsync(string tenant, DateOnly day, int max, CancellationToken cancellationToken) {
        var key = tenant + "|" + day.ToString("O", CultureInfo.InvariantCulture);
        foreach (var stale in _counts.Keys.Where(k => !k.EndsWith(day.ToString("O", CultureInfo.InvariantCulture), StringComparison.Ordinal))) {
            _counts.TryRemove(stale, out _);
        }
        var used = _counts.AddOrUpdate(key, 1, (_, n) => n + 1);
        return Task.FromResult(used <= max);
    }
}

internal sealed class RedisAlertRunBudget(IConnectionMultiplexer redis) : IAlertRunBudget {
    private const string KeyPrefix = "tacticalrmm:alert-worker:runs:";

    public async Task<bool> TryConsumeAsync(string tenant, DateOnly day, int max, CancellationToken cancellationToken) {
        var key = (RedisKey)(KeyPrefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(tenant)))[..32] + ":"
            + day.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
        var db = redis.GetDatabase();
        var used = await db.StringIncrementAsync(key).WaitAsync(cancellationToken).ConfigureAwait(false);
        if (used == 1) {
            await db.KeyExpireAsync(key, TimeSpan.FromDays(2)).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        return used <= max;
    }
}
