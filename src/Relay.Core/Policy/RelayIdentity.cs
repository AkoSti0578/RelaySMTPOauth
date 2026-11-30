using System.Net;
using Relay.Core.Configuration;
using Relay.Core.Security;

namespace Relay.Core.Policy;

public enum IdentityKind
{
    Account,
    IpRule,
}

/// <summary>Who is relaying: an authenticated relay account or an anonymous IP allowlist rule.</summary>
public sealed record RelayIdentity(
    IdentityKind Kind,
    string Id,
    string Name,
    IReadOnlyList<string> AllowedSenders,
    string? OutboundProfileId)
{
    public static RelayIdentity FromAccount(RelayAccountConfig account) =>
        new(IdentityKind.Account, account.Id, account.Username, account.AllowedSenders.ToArray(), Blank(account.OutboundProfileId));

    public static RelayIdentity FromRule(IpRuleConfig rule) =>
        new(IdentityKind.IpRule, rule.Id, string.IsNullOrWhiteSpace(rule.Name) ? rule.Network : rule.Name,
            rule.AllowedSenders.ToArray(), Blank(rule.OutboundProfileId));

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}

public static class IdentityResolver
{
    /// <summary>Finds an enabled account by username (case-insensitive).</summary>
    public static RelayAccountConfig? FindAccount(RelayConfig config, string? username)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            return null;
        }

        return config.Accounts.FirstOrDefault(a =>
            a.Enabled && string.Equals(a.Username.Trim(), username.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Finds the enabled IP rule that matches the address. When several rules match, the most
    /// specific one (longest prefix) wins.
    /// </summary>
    public static IpRuleConfig? FindIpRule(RelayConfig config, IPAddress address)
    {
        IpRuleConfig? best = null;
        var bestPrefix = -1;
        foreach (var rule in config.IpRules)
        {
            if (!rule.Enabled || !IpRange.TryParse(rule.Network, out var range))
            {
                continue;
            }

            if (range.Value.Contains(address) && range.Value.PrefixLength > bestPrefix)
            {
                best = rule;
                bestPrefix = range.Value.PrefixLength;
            }
        }

        return best;
    }

    /// <summary>The outbound profile for an identity: its own profile or the default profile.</summary>
    public static OutboundProfileConfig? ResolveProfile(RelayConfig config, string? profileId)
    {
        var id = string.IsNullOrWhiteSpace(profileId) ? config.DefaultOutboundProfileId : profileId;
        if (string.IsNullOrWhiteSpace(id))
        {
            // A single profile is the implicit default.
            return config.OutboundProfiles.Count == 1 ? config.OutboundProfiles[0] : null;
        }

        return config.OutboundProfiles.FirstOrDefault(p => p.Id == id);
    }
}
