using System.Net;
using Relay.Core.Configuration;
using Relay.Core.Policy;
using Relay.Core.Security;

namespace Relay.Tests.Unit;

public class IpMatchingTests
{
    [Theory]
    [InlineData("192.168.1.0/24", "192.168.1.1", true)]
    [InlineData("192.168.1.0/24", "192.168.1.255", true)]
    [InlineData("192.168.1.0/24", "192.168.2.1", false)]
    [InlineData("10.0.0.0/8", "10.200.3.4", true)]
    [InlineData("10.0.0.0/8", "11.0.0.1", false)]
    [InlineData("192.168.1.50", "192.168.1.50", true)]
    [InlineData("192.168.1.50", "192.168.1.51", false)]
    [InlineData("192.168.1.50/32", "192.168.1.50", true)]
    [InlineData("172.16.0.0/12", "172.31.255.255", true)]
    [InlineData("172.16.0.0/12", "172.32.0.1", false)]
    [InlineData("0.0.0.0/0", "8.8.8.8", true)]
    [InlineData("2001:db8::/32", "2001:db8:1::5", true)]
    [InlineData("2001:db8::/32", "2001:db9::1", false)]
    [InlineData("fe80::1", "fe80::1", true)]
    public void Range_contains(string network, string address, bool expected)
    {
        Assert.True(IpRange.TryParse(network, out var range));
        Assert.Equal(expected, range!.Value.Contains(IPAddress.Parse(address)));
    }

    [Fact]
    public void Ipv4_mapped_ipv6_address_matches_ipv4_range()
    {
        Assert.True(IpRange.TryParse("192.168.1.0/24", out var range));
        Assert.True(range!.Value.Contains(IPAddress.Parse("::ffff:192.168.1.20")));
    }

    [Fact]
    public void Host_bits_in_cidr_are_masked()
    {
        Assert.True(IpRange.TryParse("192.168.1.77/24", out var range));
        Assert.True(range!.Value.Contains(IPAddress.Parse("192.168.1.1")));
        Assert.Equal("192.168.1.0/24", range.Value.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("192.168.1.0/33")]
    [InlineData("192.168.1.0/-1")]
    [InlineData("300.1.1.1")]
    [InlineData("printer")]
    [InlineData("192.168.1.0/abc")]
    [InlineData("2001:db8::/129")]
    public void Invalid_input_is_rejected(string text)
    {
        Assert.False(IpRange.TryParse(text, out _));
    }

    [Fact]
    public void Most_specific_ip_rule_wins()
    {
        var config = new RelayConfig
        {
            IpRules =
            {
                new IpRuleConfig { Name = "LAN", Network = "192.168.0.0/16" },
                new IpRuleConfig { Name = "Printer", Network = "192.168.10.25" },
                new IpRuleConfig { Name = "Subnet", Network = "192.168.10.0/24" },
            },
        };

        Assert.Equal("Printer", IdentityResolver.FindIpRule(config, IPAddress.Parse("192.168.10.25"))!.Name);
        Assert.Equal("Subnet", IdentityResolver.FindIpRule(config, IPAddress.Parse("192.168.10.26"))!.Name);
        Assert.Equal("LAN", IdentityResolver.FindIpRule(config, IPAddress.Parse("192.168.20.1"))!.Name);
        Assert.Null(IdentityResolver.FindIpRule(config, IPAddress.Parse("10.0.0.1")));
    }

    [Fact]
    public void Disabled_and_invalid_rules_are_ignored()
    {
        var config = new RelayConfig
        {
            IpRules =
            {
                new IpRuleConfig { Name = "Disabled", Network = "10.0.0.0/8", Enabled = false },
                new IpRuleConfig { Name = "Broken", Network = "not-an-ip" },
            },
        };

        Assert.Null(IdentityResolver.FindIpRule(config, IPAddress.Parse("10.1.1.1")));
    }
}
