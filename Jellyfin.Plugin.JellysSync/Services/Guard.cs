using System.Collections.Concurrent;

namespace Jellyfin.Plugin.JellysSync.Services;

/// <summary>In-memory replay protection and failure rate limits. Resets when Jellyfin restarts.</summary>
public static class Guard
{
    private const int MaxNonces = 50_000;
    private const int MaxFailureKeys = 10_000;

    private static readonly ConcurrentDictionary<string, long> Nonces = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, Window> Failures = new(StringComparer.Ordinal);

    /// <summary>True the first time a sender uses a nonce; false if it was seen within the signature lifetime (a replay).</summary>
    public static bool TryUseNonce(string senderId, string nonce)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (Nonces.Count > MaxNonces)
        {
            foreach (var (key, expires) in Nonces)
            {
                if (expires < now)
                {
                    Nonces.TryRemove(key, out _);
                }
            }
        }

        return Nonces.TryAdd(senderId + ":" + nonce, now + (2 * Signing.MaxSkewSeconds) + 5);
    }

    /// <summary>True when <paramref name="key"/> has failed <paramref name="max"/> times within <paramref name="window"/>.</summary>
    public static bool IsLimited(string key, int max, TimeSpan window)
        => Failures.TryGetValue(key, out var w) && w.Count(window) >= max;

    public static void Fail(string key, TimeSpan window)
    {
        if (Failures.Count > MaxFailureKeys)
        {
            foreach (var (k, w) in Failures)
            {
                if (w.Count(window) == 0)
                {
                    Failures.TryRemove(k, out _);
                }
            }
        }

        Failures.GetOrAdd(key, _ => new Window()).Add();
    }

    public static void Reset(string key) => Failures.TryRemove(key, out _);

    private sealed class Window
    {
        private readonly Queue<DateTime> _hits = new();

        public void Add()
        {
            lock (_hits)
            {
                _hits.Enqueue(DateTime.UtcNow);
                while (_hits.Count > 100)
                {
                    _hits.Dequeue();
                }
            }
        }

        public int Count(TimeSpan window)
        {
            lock (_hits)
            {
                var cutoff = DateTime.UtcNow - window;
                while (_hits.Count > 0 && _hits.Peek() < cutoff)
                {
                    _hits.Dequeue();
                }

                return _hits.Count;
            }
        }
    }
}
