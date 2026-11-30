using Relay.Core.Configuration;
using Relay.Core.Platform;

namespace Relay.Service;

/// <summary>
/// Command-line actions run by the MSI as deferred custom actions (as SYSTEM):
/// <c>--configure-firewall [--scope &lt;scope&gt;]</c> and <c>--remove-firewall</c>.
/// </summary>
internal static class InstallerCommands
{
    public static bool TryRun(string[] args, out int exitCode)
    {
        exitCode = 0;
        if (args.Contains("--remove-firewall", StringComparer.OrdinalIgnoreCase))
        {
            FirewallRule.RemoveAsync().GetAwaiter().GetResult();
            return true;
        }

        if (!args.Contains("--configure-firewall", StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            var paths = RelayPaths.Default();
            paths.EnsureDirectories();
            var store = new ConfigStore(paths.ConfigFile);

            RelayConfig config;
            if (store.Exists)
            {
                // Upgrade / repair: the existing configuration is leading.
                config = store.Load();
            }
            else
            {
                // First installation: seed the firewall scope from the MSI property.
                config = DefaultConfig.Create();
                var scope = ValueAfter(args, "--scope");
                if (scope is not null && FirewallRule.IsValidScope(scope))
                {
                    config.Firewall.RemoteScope = scope.Trim();
                }

                store.Save(config);
            }

            Console.WriteLine(FirewallRule.SyncAsync(config).GetAwaiter().GetResult());
        }
        catch (Exception ex)
        {
            // Never fail the installation because of the firewall; the admin tool can fix it later.
            Console.Error.WriteLine(ex.Message);
            exitCode = 0;
        }

        return true;
    }

    private static string? ValueAfter(string[] args, string name)
    {
        var index = Array.FindIndex(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }
}
