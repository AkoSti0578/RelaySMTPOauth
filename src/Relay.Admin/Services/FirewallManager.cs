using System.Diagnostics;
using System.Text.RegularExpressions;
using Relay.Core;
using Relay.Core.Configuration;

namespace Relay.Admin.Services;

/// <summary>
/// Keeps the inbound Windows Firewall rule "AKO SMTP Relay" in sync with the enabled listener ports
/// (the MSI creates the initial rule with the same name).
/// </summary>
public static partial class FirewallManager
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

    /// <summary>Recreates the rule; returns a Dutch description of the result.</summary>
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

        var ports = config.Listeners.Where(l => l.Enabled).Select(l => l.Port).Distinct().OrderBy(p => p).ToList();

        // Exit code 1 means "no rule with this name", which is fine.
        await RunNetshAsync("advfirewall", "firewall", "delete", "rule", $"name={ProductInfo.FirewallRuleName}");
        if (ports.Count == 0)
        {
            return "Firewallregel verwijderd (geen actieve listeners).";
        }

        var scope = string.IsNullOrWhiteSpace(config.Firewall.RemoteScope) ? "any" : config.Firewall.RemoteScope.Replace(" ", "");
        var (exitCode, output) = await RunNetshAsync("advfirewall", "firewall", "add", "rule",
            $"name={ProductInfo.FirewallRuleName}", "dir=in", "action=allow", "protocol=TCP",
            $"localport={string.Join(',', ports)}", $"remoteip={scope}", "profile=any",
            "description=Inkomende SMTP voor AKO SMTP Relay");

        return exitCode == 0
            ? $"Firewallregel bijgewerkt: TCP {string.Join(", ", ports)} vanaf {scope}."
            : $"Firewallregel bijwerken mislukt: {output.Trim()}";
    }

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
