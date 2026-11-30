using System.Net;
using Microsoft.Extensions.Time.Testing;
using Relay.Core.Configuration;
using Relay.Core.Policy;
using Relay.Core.Security;

namespace Relay.Tests.Unit;

public class AuthTests
{
    private static readonly IPAddress Ip = IPAddress.Parse("192.168.1.10");

    [Fact]
    public void Account_lookup_is_case_insensitive_and_ignores_disabled_accounts()
    {
        var config = new RelayConfig
        {
            Accounts =
            {
                new RelayAccountConfig { Username = "Scanner" },
                new RelayAccountConfig { Username = "oud", Enabled = false },
            },
        };

        Assert.NotNull(IdentityResolver.FindAccount(config, "scanner"));
        Assert.NotNull(IdentityResolver.FindAccount(config, " SCANNER "));
        Assert.Null(IdentityResolver.FindAccount(config, "oud"));
        Assert.Null(IdentityResolver.FindAccount(config, ""));
        Assert.Null(IdentityResolver.FindAccount(config, null));
    }

    [Fact]
    public void Lockout_after_limit_and_release_after_lockout_period()
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-01-01T10:00:00Z"));
        var tracker = new AuthLockoutTracker(time);
        var window = TimeSpan.FromMinutes(10);
        var lockout = TimeSpan.FromMinutes(15);

        for (var i = 0; i < 4; i++)
        {
            Assert.False(tracker.RegisterFailure(Ip, 5, window, lockout));
        }

        Assert.False(tracker.IsBlocked(Ip, out _));
        Assert.True(tracker.RegisterFailure(Ip, 5, window, lockout));
        Assert.True(tracker.IsBlocked(Ip, out var until));
        Assert.Equal(time.GetUtcNow() + lockout, until);
        Assert.False(tracker.IsBlocked(IPAddress.Parse("192.168.1.11"), out _));

        time.Advance(TimeSpan.FromMinutes(16));
        Assert.False(tracker.IsBlocked(Ip, out _));
    }

    [Fact]
    public void Failures_outside_window_do_not_count()
    {
        var time = new FakeTimeProvider();
        var tracker = new AuthLockoutTracker(time);
        for (var i = 0; i < 10; i++)
        {
            Assert.False(tracker.RegisterFailure(Ip, 3, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5)));
            Assert.False(tracker.RegisterFailure(Ip, 3, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5)));
            time.Advance(TimeSpan.FromMinutes(2));
        }
    }

    [Fact]
    public void Success_resets_failure_count()
    {
        var tracker = new AuthLockoutTracker(new FakeTimeProvider());
        tracker.RegisterFailure(Ip, 3, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(5));
        tracker.RegisterFailure(Ip, 3, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(5));
        tracker.RegisterSuccess(Ip);
        Assert.False(tracker.RegisterFailure(Ip, 3, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public void Ipv4_mapped_address_shares_lockout_with_ipv4()
    {
        var tracker = new AuthLockoutTracker(new FakeTimeProvider());
        tracker.RegisterFailure(IPAddress.Parse("::ffff:192.168.1.10"), 1, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(5));
        Assert.True(tracker.IsBlocked(Ip, out _));
        Assert.Single(tracker.GetBlocked());
    }

    [Fact]
    public void Secrets_roundtrip()
    {
        var protectedValue = SecretProtector.Protect("s3cr3t~value");
        Assert.NotNull(protectedValue);
        Assert.DoesNotContain("s3cr3t", protectedValue);
        Assert.Equal("s3cr3t~value", SecretProtector.Unprotect(protectedValue));
        Assert.Null(SecretProtector.Protect(""));
        Assert.Null(SecretProtector.Unprotect(null));
    }
}
