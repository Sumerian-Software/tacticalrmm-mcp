using System.Collections.Concurrent;

namespace TacticalRmmMcp.Modules.Triggers;

/// <summary>Caps hand-fired deliveries per trigger, so a looping or misled model can't flood a receiver.</summary>
internal sealed class TriggerManualFireLimiter(TimeProvider clock) {
    internal const int MaxFires = 10;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> _fires = new(StringComparer.Ordinal);

    public bool TryAcquire(string trigger) {
        var times = _fires.GetOrAdd(trigger, _ => new Queue<DateTimeOffset>());
        lock (times) {
            var now = clock.GetUtcNow();
            while (times.Count > 0 && times.Peek() <= now - Window) {
                times.Dequeue();
            }
            if (times.Count >= MaxFires) {
                return false;
            }
            times.Enqueue(now);
            return true;
        }
    }
}
