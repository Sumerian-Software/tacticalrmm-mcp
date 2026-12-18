using System.Collections.Concurrent;

namespace TacticalRmmMcp.Modules.Triggers;

/// <summary>Caps hand-fired deliveries per caller and per trigger, so a looping or misled model can't flood a receiver.</summary>
internal sealed class TriggerManualFireLimiter(TimeProvider clock) {
    internal const int MaxFires = 10;
    internal const int MaxFiresPerTrigger = 30;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> _fires = new(StringComparer.Ordinal);

    public bool TryAcquire(string trigger, string caller) {
        var perCaller = _fires.GetOrAdd(trigger + "\n" + caller, _ => new Queue<DateTimeOffset>());
        var perTrigger = _fires.GetOrAdd(trigger, _ => new Queue<DateTimeOffset>());
        lock (perTrigger) {
            lock (perCaller) {
                var now = clock.GetUtcNow();
                Prune(perCaller, now);
                Prune(perTrigger, now);
                if (perCaller.Count >= MaxFires || perTrigger.Count >= MaxFiresPerTrigger) {
                    return false;
                }
                perCaller.Enqueue(now);
                perTrigger.Enqueue(now);
                return true;
            }
        }
    }

    private static void Prune(Queue<DateTimeOffset> times, DateTimeOffset now) {
        while (times.Count > 0 && times.Peek() <= now - Window) {
            times.Dequeue();
        }
    }
}
