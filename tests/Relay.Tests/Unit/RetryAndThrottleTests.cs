using Microsoft.Extensions.Time.Testing;
using Relay.Core.Configuration;
using Relay.Core.Outbound;
using Relay.Core.Queue;

namespace Relay.Tests.Unit;

public class RetryAndThrottleTests
{
    private static readonly DateTimeOffset Received = DateTimeOffset.Parse("2026-03-01T08:00:00Z");

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 5)]
    [InlineData(3, 15)]
    [InlineData(4, 60)]
    [InlineData(5, 60)]
    [InlineData(12, 60)]
    public void Backoff_follows_schedule_and_repeats_last_value(int attempts, int expectedMinutes)
    {
        var now = Received + TimeSpan.FromMinutes(10);
        var next = RetrySchedule.NextAttempt(attempts, Received, now, new QueueSettings());
        Assert.Equal(now + TimeSpan.FromMinutes(expectedMinutes), next);
    }

    [Fact]
    public void Expired_message_returns_null()
    {
        var settings = new QueueSettings { MaxRetryHours = 24 };
        Assert.Null(RetrySchedule.NextAttempt(30, Received, Received + TimeSpan.FromHours(24), settings));
        Assert.Null(RetrySchedule.NextAttempt(30, Received, Received + TimeSpan.FromHours(25), settings));
    }

    [Fact]
    public void Last_attempt_is_capped_at_expiry()
    {
        var settings = new QueueSettings { MaxRetryHours = 24 };
        var now = Received + TimeSpan.FromHours(23.5);
        Assert.Equal(Received + TimeSpan.FromHours(24), RetrySchedule.NextAttempt(10, Received, now, settings));
    }

    [Fact]
    public void Custom_schedule_and_invalid_values()
    {
        var settings = new QueueSettings { RetryScheduleMinutes = new() { 2, 0, -5, 30 } };
        var now = Received;
        Assert.Equal(now + TimeSpan.FromMinutes(2), RetrySchedule.NextAttempt(1, Received, now, settings));
        Assert.Equal(now + TimeSpan.FromMinutes(30), RetrySchedule.NextAttempt(2, Received, now, settings));

        var empty = new QueueSettings { RetryScheduleMinutes = new() };
        Assert.Equal(now + TimeSpan.FromMinutes(1), RetrySchedule.NextAttempt(1, Received, now, empty));
    }

    [Fact]
    public void Throttle_allows_limit_per_minute_per_mailbox()
    {
        var time = new FakeTimeProvider(Received);
        var throttle = new MailboxThrottle(time);

        for (var i = 0; i < 30; i++)
        {
            Assert.Equal(TimeSpan.Zero, throttle.TryAcquire("relay@klant.nl", 30));
            time.Advance(TimeSpan.FromSeconds(1));
        }

        // 31st within the minute must wait until the first one leaves the window.
        var wait = throttle.TryAcquire("relay@klant.nl", 30);
        Assert.Equal(TimeSpan.FromSeconds(30), wait);

        // Another mailbox is independent; mailbox names are case-insensitive.
        Assert.Equal(TimeSpan.Zero, throttle.TryAcquire("other@klant.nl", 30));
        Assert.NotEqual(TimeSpan.Zero, throttle.TryAcquire("RELAY@klant.nl", 30));

        time.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(TimeSpan.Zero, throttle.TryAcquire("relay@klant.nl", 30));
        Assert.Equal(30, throttle.CurrentCount("relay@klant.nl"));
    }

    [Fact]
    public async Task Throttle_wait_completes_when_time_advances()
    {
        var time = new FakeTimeProvider(Received);
        var throttle = new MailboxThrottle(time);
        Assert.Equal(TimeSpan.Zero, throttle.TryAcquire("m@k.nl", 1));

        var waiting = throttle.WaitAsync("m@k.nl", 1, CancellationToken.None);
        Assert.False(waiting.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(61));
        await waiting.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
