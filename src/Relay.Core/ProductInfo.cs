namespace Relay.Core;

/// <summary>Names shared by the service, the admin tool and the installer.</summary>
public static class ProductInfo
{
    public const string ProductName = "Yellow Spring SMTP Relay";

    /// <summary>Windows service name (also used in the WiX installer).</summary>
    public const string ServiceName = "YellowSpringSmtpRelay";

    /// <summary>Windows Event Log source (created by the MSI).</summary>
    public const string EventLogSource = "Yellow Spring SMTP Relay";

    /// <summary>Name of the Windows Firewall rule managed by the MSI and the admin tool.</summary>
    public const string FirewallRuleName = "Yellow Spring SMTP Relay";

    public const string MainLogPrefix = "relay-";

    public const string MessageLogPrefix = "messages-";
}
