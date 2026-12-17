using System.Globalization;
using ModelContextProtocol.Protocol;

namespace TacticalRmmMcp.Modules.TacticalRmm.Caching;

/// <summary>Collects one tool call's cache hits so its result can say it holds cached data.</summary>
internal sealed class TacticalRmmCacheObservation : IDisposable {
    internal const string ClearCacheToolName = "trmm_clear_cache";

    private static readonly AsyncLocal<TacticalRmmCacheObservation?> CurrentScope = new();

    private readonly TacticalRmmCacheObservation? _previous;
    private readonly Lock _gate = new();
    private DateTimeOffset? _oldestHit;

    private TacticalRmmCacheObservation(TacticalRmmCacheObservation? previous) {
        _previous = previous;
    }

    public DateTimeOffset? OldestHit {
        get {
            lock (_gate) {
                return _oldestHit;
            }
        }
    }

    public static TacticalRmmCacheObservation Begin() {
        var observation = new TacticalRmmCacheObservation(CurrentScope.Value);
        CurrentScope.Value = observation;
        return observation;
    }

    internal static void RecordHit(DateTimeOffset cachedAt) {
        var observation = CurrentScope.Value;
        if (observation is null) {
            return;
        }
        lock (observation._gate) {
            if (observation._oldestHit is null || cachedAt < observation._oldestHit) {
                observation._oldestHit = cachedAt;
            }
        }
    }

    public void Dispose() => CurrentScope.Value = _previous;

    internal static string Notice(DateTimeOffset cachedAt, DateTimeOffset now) {
        var age = Math.Max(0, (long)(now - cachedAt).TotalSeconds);
        return string.Create(CultureInfo.InvariantCulture,
            $"[cache] Served from cache: cached_at={cachedAt.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ} (age {age}s). " +
            $"For fresh data, call {ClearCacheToolName} and repeat the request.");
    }

    internal static void AppendNotice(CallToolResult result, DateTimeOffset? cachedAt, DateTimeOffset now) {
        if (cachedAt is null || result.IsError == true) {
            return;
        }
        var notice = Notice(cachedAt.Value, now);
        if (result.Content.LastOrDefault() is TextContentBlock text) {
            text.Text += "\n\n" + notice;
        } else {
            result.Content.Add(new TextContentBlock { Text = notice });
        }
    }
}
