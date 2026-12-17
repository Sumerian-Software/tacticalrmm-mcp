namespace TacticalRmmMcp.Modules.TacticalRmm.Caching;

internal enum TacticalRmmEvictionScope {
    Resource,
    Global,
    Session
}

internal sealed class TacticalRmmCacheMetrics {
    private readonly long[] _hits = new long[Enum.GetValues<TacticalRmmCacheTier>().Length];
    private readonly long[] _misses = new long[Enum.GetValues<TacticalRmmCacheTier>().Length];
    private readonly long[] _invalidations = new long[Enum.GetValues<TacticalRmmEvictionScope>().Length];
    private long _evictions;
    private long _oversize;
    private long _bypassed;

    public long Hits(TacticalRmmCacheTier tier) => Interlocked.Read(ref _hits[(int)tier]);
    public long Misses(TacticalRmmCacheTier tier) => Interlocked.Read(ref _misses[(int)tier]);
    public long Evictions => Interlocked.Read(ref _evictions);
    public long Invalidations(TacticalRmmEvictionScope scope) => Interlocked.Read(ref _invalidations[(int)scope]);
    public long Oversize => Interlocked.Read(ref _oversize);
    public long Bypassed => Interlocked.Read(ref _bypassed);

    internal void Hit(TacticalRmmCacheTier tier) => Interlocked.Increment(ref _hits[(int)tier]);
    internal void Miss(TacticalRmmCacheTier tier) => Interlocked.Increment(ref _misses[(int)tier]);
    internal void Evicted(int tags, TacticalRmmEvictionScope scope) {
        Interlocked.Add(ref _evictions, tags);
        Interlocked.Increment(ref _invalidations[(int)scope]);
    }
    internal void TooLarge() => Interlocked.Increment(ref _oversize);
    internal void Bypass() => Interlocked.Increment(ref _bypassed);
}
