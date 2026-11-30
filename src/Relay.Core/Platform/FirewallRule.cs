using System.Diagnostics;
using System.Text.RegularExpressions;
using Relay.Core.Configuration;

namespace Relay.Core.Platform;

/// <summary>
/// Manages the inbound Windows Firewall rule "Yellow Spring SMTP Relay" with netsh. The rule allows TCP to the ports
/// of all enabled listeners, restricted to <see cref="FirewallSettings.RemoteScope"/>.
/// Used by the MSI (custom action via the service executable) and by the admin tool on save.
/// </summary>
public static partial class FirewallRule
{
    private static readonly string[] Keywords = { "localsubnet", "dns", "dhcp", "wins", "defaultgateway", "any" };

    [GeneratedRegex(@"^[0-9A-Fa-f\.:/\-]+$")]
    private static partial Regex AddressRegex();

    public static bool IsValidScope(string? scope)
    {
        if (string.IsNullOrWhiteSpace(scope))
        {
            return true;
        }

        return scope.Split(',').All(part =>
        {
            var p = part.Trim();
            return p.Length > 0 && (Keywords.Contains(p, StringComparer.OrdinalIgnoreCase) || AddressRegex().IsMatch(p));
        });
    }

    public static IReadOnlyList<int> PortsFor(RelayConfig config) =>
        config.Listeners.Where(l => l.Enabled).Select(l => l.Port).Distinct().OrderBy(p => p).ToList();

    /// <summary>Recreates the rule from the configuration; returns a Dutch description of the result.</summary>
    public static async Task<string> SyncAsync(RelayConfig config)
    {
        if (!config.Firewall.ManageFirewall)
        {
            return "Firewallbeheer staat uit.";
        }

        if (!IsValidScope(config.Firewall.RemoteScope))
        {
            return "Firewallregel niet bijgewerkt: ongeldige bereik-instelling.";
        }

        var ports = PortsFor(config);
        await RemoveAsync();
        if (ports.Count == 0)
        {
            return "Firewallregel verwijderd (geen actieve listeners).";
        }

        var scope = string.IsNullOrWhiteSpace(config.Firewall.RemoteScope) ? "any" : config.Firewall.RemoteScope.Replace(" ", "");
        var (exitCode, output) = await RunNetshAsync("advfirewall", "firewall", "add", "rule",
            $"name={ProductInfo.FirewallRuleName}", "dir=in", "action=allow", "protocol=TCP",
            $"localport={string.Join(',', ports)}", $"remoteip={scope}", "profile=any",
            "description=Inkomende SMTP voor Yellow Spring SMTP Relay");

        return exitCode == 0
            ? $"Firewallregel bijgewerkt: TCP {string.Join(", ", ports)} vanaf {scope}."
            : $"Firewallregel bijwerken mislukt: {output.Trim()}";
    }

    /// <summary>Removes the rule (exit code 1 = no such rule, which is fine).</summary>
    public static async Task RemoveAsync() =>
        await RunNetshAsync("advfirewall", "firewall", "delete", "rule", $"name={ProductInfo.FirewallRuleName}");

    private static async Task<(int ExitCode, string Output)> RunNetshAsync(params string[] arguments)
    {
        var info = new ProcessStartInfo("netsh")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using var process = Process.Start(info) ?? throw new InvalidOperationException("netsh kon niet worden gestart.");
        var output = await process.StandardOutput.ReadToEndAsync() + await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, output);
    }
}
