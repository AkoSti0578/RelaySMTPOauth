using System.Collections.Concurrent;
using System.Net;

namespace Relay.Core.Security;

/// <summary>
/// Counts failed AUTH attempts per remote IP and temporarily blocks an IP that exceeds the limit.
/// </summary>
public sealed class AuthLockoutTracker
{
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<IPAddress, Entry> _entries = new();

    public AuthLockoutTracker(TimeProvider time)
    {
        _time = time;
    }

    public bool IsBlocked(IPAddress address, out DateTimeOffset blockedUntil)
    {
        blockedUntil = default;
        if (!_entries.TryGetValue(IpRange.Normalize(address), out var entry))
        {
            return false;
        }

        lock (entry)
        {
            if (entry.BlockedUntil is { } until && until > _time.GetUtcNow())
            {
                blockedUntil = until;
                return true;
            }
        }

        return false;
    }

    /// <summary>Registers a failure; returns true when the IP is now blocked.</summary>
    public bool RegisterFailure(IPAddress address, int limit, TimeSpan window, TimeSpan lockout)
    {
        var now = _time.GetUtcNow();
        var entry = _entries.GetOrAdd(IpRange.Normalize(address), _ => new Entry());
        lock (entry)
        {
            entry.Failures.RemoveAll(t => t <= now - window);
            entry.Failures.Add(now);
            if (entry.Failures.Count >= Math.Max(1, limit))
            {
                entry.BlockedUntil = now + lockout;
                entry.Failures.Clear();
                return true;
            }

            return false;
        }
    }

    public void RegisterSuccess(IPAddress address) => _entries.TryRemove(IpRange.Normalize(address), out _);

    /// <summary>Currently blocked addresses (for status display).</summary>
    public IReadOnlyList<(IPAddress Address, DateTimeOffset Until)> GetBlocked()
    {
        var now = _time.GetUtcNow();
        var result = new List<(IPAddress, DateTimeOffset)>();
        foreach (var (address, entry) in _entries)
        {
            lock (entry)
            {
                if (entry.BlockedUntil is { } until && until > now)
                {
                    result.Add((address, until));
                }
            }
        }

        return result;
    }

    /// <summary>Removes stale entries; called periodically.</summary>
    public void Cleanup(TimeSpan window)
    {
        var now = _time.GetUtcNow();
        foreach (var (address, entry) in _entries)
        {
            lock (entry)
            {
                var blocked = entry.BlockedUntil is { } until && until > now;
                if (!blocked && entry.Failures.TrueForAll(t => t <= now - window))
                {
                    _entries.TryRemove(address, out _);
                }
            }
        }
    }

    private sealed class Entry
    {
        public List<DateTimeOffset> Failures { get; } = new();

        public DateTimeOffset? BlockedUntil { get; set; }
    }
}
