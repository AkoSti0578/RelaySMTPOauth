using System.Text.Json.Serialization;

namespace Relay.Core.Configuration;

/// <summary>TLS behaviour of an inbound listener.</summary>
public enum TlsMode
{
    /// <summary>Plain SMTP, STARTTLS is not offered.</summary>
    None,
    /// <summary>STARTTLS is offered but not required.</summary>
    StartTlsOptional,
    /// <summary>STARTTLS must be issued before MAIL FROM is accepted.</summary>
    StartTlsRequired,
    /// <summary>TLS from the first byte (SMTPS, usually port 465).</summary>
    ImplicitTls,
}

/// <summary>Where the TLS server certificate of a listener comes from.</summary>
public enum CertificateSource
{
    None,
    /// <summary>LocalMachine\My certificate store, selected by thumbprint.</summary>
    Store,
    /// <summary>PFX file on disk with an (encrypted) password.</summary>
    Pfx,
}

public enum MinimumTlsVersion
{
    Tls10,
    Tls11,
    Tls12,
    Tls13,
}

public enum OutboundAuthMethod
{
    Certificate,
    ClientSecret,
}

/// <summary>How the From address is handled when relaying to Exchange Online.</summary>
public enum SenderMode
{
    /// <summary>Keep the original From (requires SendAs permission in EXO).</summary>
    Preserve,
    /// <summary>From becomes the sending mailbox, original address moves to Reply-To.</summary>
    Rewrite,
}

/// <summary>Root configuration document, persisted as config.json.</summary>
public sealed class RelayConfig
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    /// <summary>Host name used in the SMTP greeting/EHLO.</summary>
    public string ServerName { get; set; } = Environment.MachineName;

    public List<ListenerConfig> Listeners { get; set; } = new();

    public List<RelayAccountConfig> Accounts { get; set; } = new();

    public List<IpRuleConfig> IpRules { get; set; } = new();

    public List<OutboundProfileConfig> OutboundProfiles { get; set; } = new();

    /// <summary>Profile used when an account / IP rule has no explicit profile.</summary>
    public string? DefaultOutboundProfileId { get; set; }

    public ProtectionSettings Protection { get; set; } = new();

    public QueueSettings Queue { get; set; } = new();

    public LoggingSettings Logging { get; set; } = new();

    public FirewallSettings Firewall { get; set; } = new();
}

public sealed class ListenerConfig
{
    public string Id { get; set; } = NewId();

    public string Name { get; set; } = "";

    public bool Enabled { get; set; } = true;

    /// <summary>IP address to bind to. 0.0.0.0 = all IPv4 addresses, :: = all IPv6 addresses.</summary>
    public string BindAddress { get; set; } = "0.0.0.0";

    public int Port { get; set; } = 25;

    public TlsMode TlsMode { get; set; } = TlsMode.None;

    public CertificateSource CertificateSource { get; set; } = CertificateSource.None;

    public string? CertificateThumbprint { get; set; }

    public string? PfxPath { get; set; }

    /// <summary>DPAPI-protected PFX password (see <see cref="Security.SecretProtector"/>).</summary>
    public string? PfxPasswordProtected { get; set; }

    public MinimumTlsVersion MinimumTlsVersion { get; set; } = MinimumTlsVersion.Tls12;

    /// <summary>Allow AUTH LOGIN/PLAIN on an unencrypted connection (legacy printers only).</summary>
    public bool AllowAuthWithoutTls { get; set; }

    /// <summary>Maximum number of simultaneous connections on this listener.</summary>
    public int MaxConnections { get; set; } = 50;

    internal static string NewId() => Guid.NewGuid().ToString("N");
}

public sealed class RelayAccountConfig
{
    public string Id { get; set; } = ListenerConfig.NewId();

    public string Username { get; set; } = "";

    /// <summary>PBKDF2 hash, see <see cref="Security.PasswordHasher"/>. Never plaintext.</summary>
    public string? PasswordHash { get; set; }

    public bool Enabled { get; set; } = true;

    public string? Description { get; set; }

    /// <summary>Allowed sender patterns, e.g. "*@klant.nl" or "scanner@klant.nl". Empty = any sender.</summary>
    public List<string> AllowedSenders { get; set; } = new();

    /// <summary>Optional outbound profile; falls back to the default profile.</summary>
    public string? OutboundProfileId { get; set; }
}

public sealed class IpRuleConfig
{
    public string Id { get; set; } = ListenerConfig.NewId();

    public string Name { get; set; } = "";

    /// <summary>Single IP address or CIDR range (IPv4 or IPv6).</summary>
    public string Network { get; set; } = "";

    public bool Enabled { get; set; } = true;

    public string? Description { get; set; }

    /// <summary>Allowed sender patterns. Empty = any sender.</summary>
    public List<string> AllowedSenders { get; set; } = new();

    public string? OutboundProfileId { get; set; }
}

public sealed class OutboundProfileConfig
{
    public const string DefaultSmtpHost = "smtp.office365.com";
    public const int DefaultSmtpPort = 587;

    public string Id { get; set; } = ListenerConfig.NewId();

    public string Name { get; set; } = "";

    public bool Enabled { get; set; } = true;

    /// <summary>Entra ID tenant id (GUID) or verified domain.</summary>
    public string TenantId { get; set; } = "";

    /// <summary>Application (client) id of the app registration.</summary>
    public string ClientId { get; set; } = "";

    public OutboundAuthMethod AuthMethod { get; set; } = OutboundAuthMethod.Certificate;

    /// <summary>Thumbprint of the client certificate in LocalMachine\My.</summary>
    public string? CertificateThumbprint { get; set; }

    /// <summary>DPAPI-protected client secret.</summary>
    public string? ClientSecretProtected { get; set; }

    /// <summary>UPN of the mailbox used for XOAUTH2 login.</summary>
    public string SendingMailbox { get; set; } = "";

    public SenderMode SenderMode { get; set; } = SenderMode.Rewrite;

    /// <summary>Messages per minute for this mailbox (EXO SMTP AUTH limit is 30).</summary>
    public int MaxMessagesPerMinute { get; set; } = 30;

    /// <summary>Optional profile used when this profile fails with a transient error.</summary>
    public string? FailoverProfileId { get; set; }

    /// <summary>Not exposed in the GUI; overridable for testing.</summary>
    public string SmtpHost { get; set; } = DefaultSmtpHost;

    /// <summary>Not exposed in the GUI; overridable for testing.</summary>
    public int SmtpPort { get; set; } = DefaultSmtpPort;
}

public sealed class ProtectionSettings
{
    public const int DefaultMaxMessageSizeBytes = 35 * 1024 * 1024;

    /// <summary>Maximum message size in bytes (default 35 MB, same as Exchange Online).</summary>
    public int MaxMessageSizeBytes { get; set; } = DefaultMaxMessageSizeBytes;

    /// <summary>Failed AUTH attempts per IP within <see cref="AuthFailureWindowMinutes"/> before lockout.</summary>
    public int AuthFailureLimit { get; set; } = 5;

    public int AuthFailureWindowMinutes { get; set; } = 10;

    public int LockoutMinutes { get; set; } = 15;

    /// <summary>Idle timeout for an inbound session.</summary>
    public int SessionTimeoutSeconds { get; set; } = 300;
}

public sealed class QueueSettings
{
    /// <summary>Retry delays in minutes. The last value repeats until <see cref="MaxRetryHours"/>.</summary>
    public List<int> RetryScheduleMinutes { get; set; } = new() { 1, 5, 15, 60 };

    /// <summary>Messages older than this are moved to the failed folder.</summary>
    public int MaxRetryHours { get; set; } = 24;

    /// <summary>Send a non-delivery report to the original sender on permanent failure.</summary>
    public bool SendNdr { get; set; }

    /// <summary>Number of messages delivered in parallel.</summary>
    public int MaxParallelDeliveries { get; set; } = 4;
}

public sealed class LoggingSettings
{
    public int RetentionDays { get; set; } = 30;

    /// <summary>Serilog minimum level: Verbose, Debug, Information, Warning, Error.</summary>
    public string MinimumLevel { get; set; } = "Information";
}

public sealed class FirewallSettings
{
    /// <summary>Let the admin tool create/update the Windows Firewall rule for the listener ports.</summary>
    public bool ManageFirewall { get; set; } = true;

    /// <summary>Remote address scope, e.g. "LocalSubnet" or "10.0.0.0/8,192.168.10.0/24". Empty = any.</summary>
    public string RemoteScope { get; set; } = "LocalSubnet";
}
