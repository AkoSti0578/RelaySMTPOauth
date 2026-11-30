using System.Collections.Concurrent;

namespace Relay.Core.Outbound;

/// <summary>
/// Limits the number of messages sent per sending mailbox in any 60-second sliding window,
/// matching the Exchange Online SMTP AUTH limit (30 messages per minute per mailbox).
/// </summary>
public sealed class MailboxThrottle
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> _windows = new(StringComparer.OrdinalIgnoreCase);

    public MailboxThrottle(TimeProvider time)
    {
        _time = time;
    }

    /// <summary>
    /// Tries to reserve a send slot. Returns <see cref="TimeSpan.Zero"/> when reserved, otherwise the time
    /// to wait before a slot becomes available.
    /// </summary>
    public TimeSpan TryAcquire(string mailbox, int perMinute)
    {
        perMinute = Math.Max(1, perMinute);
        var window = _windows.GetOrAdd(mailbox, _ => new Queue<DateTimeOffset>());
        lock (window)
        {
            var now = _time.GetUtcNow();
            while (window.Count > 0 && window.Peek() <= now - Window)
            {
                window.Dequeue();
            }

            if (window.Count < perMinute)
            {
                window.Enqueue(now);
                return TimeSpan.Zero;
            }

            // Wait until the oldest send in the window falls out of it.
            var oldest = window.Count > perMinute ? window.ElementAt(window.Count - perMinute) : window.Peek();
            var wait = oldest + Window - now;
            return wait > TimeSpan.Zero ? wait : TimeSpan.FromMilliseconds(10);
        }
    }

    /// <summary>Waits until a send slot is available.</summary>
    public async Task WaitAsync(string mailbox, int perMinute, CancellationToken cancellationToken)
    {
        while (true)
        {
            var wait = TryAcquire(mailbox, perMinute);
            if (wait == TimeSpan.Zero)
            {
                return;
            }

            await Task.Delay(wait, _time, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Number of sends in the current window (for status display).</summary>
    public int CurrentCount(string mailbox)
    {
        if (!_windows.TryGetValue(mailbox, out var window))
        {
            return 0;
        }

        lock (window)
        {
            var now = _time.GetUtcNow();
            return window.Count(t => t > now - Window);
        }
    }
}
