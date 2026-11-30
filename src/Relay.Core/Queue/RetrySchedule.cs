using Relay.Core.Configuration;

namespace Relay.Core.Queue;

public static class RetrySchedule
{
    private static readonly int[] DefaultSchedule = { 1, 5, 15, 60 };

    /// <summary>
    /// Computes the next attempt after a transient failure. <paramref name="attempts"/> is the number
    /// of attempts made so far (including the one that just failed). Returns null when the message
    /// has expired and must be moved to the failed folder.
    /// </summary>
    public static DateTimeOffset? NextAttempt(int attempts, DateTimeOffset receivedUtc, DateTimeOffset now, QueueSettings settings)
    {
        var expiry = receivedUtc + TimeSpan.FromHours(Math.Max(1, settings.MaxRetryHours));
        if (now >= expiry)
        {
            return null;
        }

        var schedule = settings.RetryScheduleMinutes.Where(m => m > 0).ToArray();
        if (schedule.Length == 0)
        {
            schedule = DefaultSchedule;
        }

        var index = Math.Clamp(attempts - 1, 0, schedule.Length - 1);
        var next = now + TimeSpan.FromMinutes(schedule[index]);

        // One final attempt exactly at the expiry moment.
        return next > expiry ? expiry : next;
    }
}
