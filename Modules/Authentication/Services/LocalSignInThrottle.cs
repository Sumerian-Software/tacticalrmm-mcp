using System.Collections.Concurrent;

namespace TacticalRmmMcp.Modules.Authentication.Services;

/// <summary>
/// Stops guessing one username's password before it reaches Tactical RMM, whose own login throttle
/// counts every sign-in through this server as a single client IP.
/// </summary>
internal sealed class LocalSignInThrottle(TimeProvider clock) {
    internal const int MaxFailures = 5;
    internal static readonly TimeSpan Window = TimeSpan.FromMinutes(15);
    private const int MaxTracked = 10_000;

    private readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> _failures = new(StringComparer.OrdinalIgnoreCase);

    public bool IsLocked(string username) {
        if (!_failures.TryGetValue(username, out var times)) {
            return false;
        }
        lock (times) {
            Prune(times);
            return times.Count >= MaxFailures;
        }
    }

    public void Failed(string username) {
        if (_failures.Count >= MaxTracked && !_failures.ContainsKey(username)) {
            foreach (var key in _failures.Keys.Take(MaxTracked / 10)) {
                _failures.TryRemove(key, out _);
            }
        }
        var times = _failures.GetOrAdd(username, _ => new Queue<DateTimeOffset>());
        lock (times) {
            Prune(times);
            times.Enqueue(clock.GetUtcNow());
        }
    }

    public void Succeeded(string username) => _failures.TryRemove(username, out _);

    private void Prune(Queue<DateTimeOffset> times) {
        var cutoff = clock.GetUtcNow() - Window;
        while (times.Count > 0 && times.Peek() < cutoff) {
            times.Dequeue();
        }
    }
}
