using System.Net;
using Relay.Core.Policy;
using Relay.Core.Security;

namespace Relay.Core.Configuration;

public enum IssueSeverity
{
    Warning,
    Error,
}

public sealed record ValidationIssue(IssueSeverity Severity, string Area, string Message)
{
    public override string ToString() => $"{(Severity == IssueSeverity.Error ? "Fout" : "Waarschuwing")} [{Area}]: {Message}";
}

/// <summary>Validates a configuration. Messages are in Dutch because they are shown in the admin tool.</summary>
public static class ConfigValidator
{
    public static IReadOnlyList<ValidationIssue> Validate(RelayConfig config)
    {
        var issues = new List<ValidationIssue>();
        void Error(string area, string message) => issues.Add(new ValidationIssue(IssueSeverity.Error, area, message));
        void Warn(string area, string message) => issues.Add(new ValidationIssue(IssueSeverity.Warning, area, message));

        var profileIds = config.OutboundProfiles.Select(p => p.Id).ToHashSet();

        // Listeners
        const string listenersArea = "Listeners";
        var bindings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var listener in config.Listeners)
        {
            var name = string.IsNullOrWhiteSpace(listener.Name) ? $"poort {listener.Port}" : listener.Name;
            if (listener.Port is < 1 or > 65535)
            {
                Error(listenersArea, $"{name}: ongeldige poort {listener.Port}.");
            }

            if (!IPAddress.TryParse(listener.BindAddress, out _))
            {
                Error(listenersArea, $"{name}: ongeldig bind-adres '{listener.BindAddress}'.");
            }

            if (listener.Enabled && !bindings.Add($"{listener.BindAddress}:{listener.Port}"))
            {
                Error(listenersArea, $"{name}: {listener.BindAddress}:{listener.Port} wordt al door een andere listener gebruikt.");
            }

            if (listener.TlsMode != TlsMode.None)
            {
                switch (listener.CertificateSource)
                {
                    case CertificateSource.None:
                        Error(listenersArea, $"{name}: TLS vereist een certificaat.");
                        break;
                    case CertificateSource.Store when string.IsNullOrWhiteSpace(listener.CertificateThumbprint):
                        if (listener.Enabled) Error(listenersArea, $"{name}: kies een certificaat uit de certificaatstore.");
                        break;
                    case CertificateSource.Pfx when string.IsNullOrWhiteSpace(listener.PfxPath):
                        if (listener.Enabled) Error(listenersArea, $"{name}: geef het pad naar het PFX-bestand op.");
                        break;
                }
            }

            if (listener.MaxConnections < 1)
            {
                Error(listenersArea, $"{name}: maximum aantal verbindingen moet minimaal 1 zijn.");
            }

            if (listener.Enabled && listener.TlsMode == TlsMode.None && listener.AllowAuthWithoutTls)
            {
                Warn(listenersArea, $"{name}: AUTH zonder TLS is toegestaan; wachtwoorden gaan onversleuteld over het netwerk.");
            }

            if (listener.MinimumTlsVersion < MinimumTlsVersion.Tls12 && listener.TlsMode != TlsMode.None)
            {
                Warn(listenersArea, $"{name}: TLS 1.0/1.1 is verouderd en moet ook in Windows (Schannel) zijn ingeschakeld.");
            }
        }

        if (!config.Listeners.Any(l => l.Enabled))
        {
            Warn(listenersArea, "Er is geen actieve listener; de relay neemt geen mail aan.");
        }

        // Accounts
        const string accountsArea = "Relay-accounts";
        var usernames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var account in config.Accounts)
        {
            if (string.IsNullOrWhiteSpace(account.Username))
            {
                Error(accountsArea, "Gebruikersnaam is leeg.");
                continue;
            }

            if (!usernames.Add(account.Username.Trim()))
            {
                Error(accountsArea, $"Gebruikersnaam '{account.Username}' komt meerdere keren voor.");
            }

            if (string.IsNullOrEmpty(account.PasswordHash))
            {
                Warn(accountsArea, $"'{account.Username}': er is geen wachtwoord ingesteld; inloggen is niet mogelijk.");
            }

            ValidateSenders(accountsArea, account.Username, account.AllowedSenders, issues);
            ValidateProfileReference(accountsArea, account.Username, account.OutboundProfileId, profileIds, issues);
        }

        // IP rules
        const string ipArea = "IP-allowlist";
        foreach (var rule in config.IpRules)
        {
            var name = string.IsNullOrWhiteSpace(rule.Name) ? rule.Network : rule.Name;
            if (!IpRange.TryParse(rule.Network, out var range))
            {
                Error(ipArea, $"{name}: '{rule.Network}' is geen geldig IP-adres of CIDR-bereik.");
            }
            else if (rule.Enabled && range.Value.PrefixLength == 0)
            {
                Warn(ipArea, $"{name}: dit bereik staat ALLE adressen toe (open relay).");
            }

            ValidateSenders(ipArea, name, rule.AllowedSenders, issues);
            ValidateProfileReference(ipArea, name, rule.OutboundProfileId, profileIds, issues);
        }

        // Outbound profiles
        const string profileArea = "Outbound-profielen";
        foreach (var profile in config.OutboundProfiles)
        {
            var name = string.IsNullOrWhiteSpace(profile.Name) ? profile.Id : profile.Name;
            if (string.IsNullOrWhiteSpace(profile.Name))
            {
                Error(profileArea, "Profielnaam is leeg.");
            }

            if (string.IsNullOrWhiteSpace(profile.TenantId))
            {
                Error(profileArea, $"{name}: Tenant ID is leeg.");
            }

            if (!Guid.TryParse(profile.ClientId, out _))
            {
                Error(profileArea, $"{name}: Client ID moet een GUID zijn.");
            }

            if (string.IsNullOrWhiteSpace(profile.SendingMailbox) || !profile.SendingMailbox.Contains('@'))
            {
                Error(profileArea, $"{name}: verzendmailbox (UPN) is ongeldig.");
            }

            if (profile.AuthMethod == OutboundAuthMethod.Certificate && string.IsNullOrWhiteSpace(profile.CertificateThumbprint))
            {
                Error(profileArea, $"{name}: kies een certificaat.");
            }

            if (profile.AuthMethod == OutboundAuthMethod.ClientSecret && string.IsNullOrEmpty(profile.ClientSecretProtected))
            {
                Error(profileArea, $"{name}: client secret is niet ingesteld.");
            }

            if (profile.MaxMessagesPerMinute is < 1 or > 10_000)
            {
                Error(profileArea, $"{name}: berichten per minuut moet tussen 1 en 10000 liggen.");
            }
            else if (profile.MaxMessagesPerMinute > 30)
            {
                Warn(profileArea, $"{name}: Exchange Online staat maximaal 30 berichten per minuut per mailbox toe via SMTP AUTH.");
            }

            if (!string.IsNullOrWhiteSpace(profile.FailoverProfileId))
            {
                if (profile.FailoverProfileId == profile.Id)
                {
                    Error(profileArea, $"{name}: een profiel kan niet zijn eigen failover zijn.");
                }
                else if (!profileIds.Contains(profile.FailoverProfileId))
                {
                    Error(profileArea, $"{name}: het failover-profiel bestaat niet.");
                }
            }

            if (string.IsNullOrWhiteSpace(profile.SmtpHost) || profile.SmtpPort is < 1 or > 65535)
            {
                Error(profileArea, $"{name}: ongeldige SMTP-server.");
            }
        }

        if (config.OutboundProfiles.Count == 0)
        {
            Warn(profileArea, "Er is nog geen outbound-profiel; berichten blijven in de queue staan.");
        }
        else if (config.OutboundProfiles.Count > 1 && string.IsNullOrWhiteSpace(config.DefaultOutboundProfileId))
        {
            Warn(profileArea, "Er is geen standaardprofiel gekozen; accounts en IP-regels zonder profiel kunnen niet verzenden.");
        }

        if (!string.IsNullOrWhiteSpace(config.DefaultOutboundProfileId) && !profileIds.Contains(config.DefaultOutboundProfileId))
        {
            Error(profileArea, "Het standaardprofiel bestaat niet.");
        }

        // General
        const string generalArea = "Instellingen";
        if (config.Protection.MaxMessageSizeBytes < 1024)
        {
            Error(generalArea, "Maximale berichtgrootte is te klein.");
        }

        if (config.Protection.AuthFailureLimit < 1 || config.Protection.AuthFailureWindowMinutes < 1 || config.Protection.LockoutMinutes < 1)
        {
            Error(generalArea, "Lockout-instellingen moeten minimaal 1 zijn.");
        }

        if (config.Protection.SessionTimeoutSeconds < 10)
        {
            Error(generalArea, "Sessie-time-out moet minimaal 10 seconden zijn.");
        }

        if (config.Queue.RetryScheduleMinutes.Count == 0 || config.Queue.RetryScheduleMinutes.Any(m => m < 1))
        {
            Error(generalArea, "Retry-schema moet uit positieve aantallen minuten bestaan.");
        }

        if (config.Queue.MaxRetryHours < 1)
        {
            Error(generalArea, "Maximale retry-duur moet minimaal 1 uur zijn.");
        }

        if (config.Queue.MaxParallelDeliveries is < 1 or > 32)
        {
            Error(generalArea, "Aantal parallelle afleveringen moet tussen 1 en 32 liggen.");
        }

        if (config.Logging.RetentionDays < 1)
        {
            Error(generalArea, "Logretentie moet minimaal 1 dag zijn.");
        }

        if (string.IsNullOrWhiteSpace(config.ServerName))
        {
            Error(generalArea, "Servernaam is leeg.");
        }

        return issues;
    }

    public static bool HasErrors(IEnumerable<ValidationIssue> issues) => issues.Any(i => i.Severity == IssueSeverity.Error);

    private static void ValidateSenders(string area, string owner, List<string> patterns, List<ValidationIssue> issues)
    {
        foreach (var pattern in patterns)
        {
            if (!SenderPatterns.IsValidPattern(pattern))
            {
                issues.Add(new ValidationIssue(IssueSeverity.Error, area, $"{owner}: ongeldig afzenderpatroon '{pattern}' (voorbeeld: *@klant.nl)."));
            }
        }
    }

    private static void ValidateProfileReference(string area, string owner, string? profileId, HashSet<string> profileIds, List<ValidationIssue> issues)
    {
        if (!string.IsNullOrWhiteSpace(profileId) && !profileIds.Contains(profileId))
        {
            issues.Add(new ValidationIssue(IssueSeverity.Error, area, $"{owner}: gekoppeld outbound-profiel bestaat niet."));
        }
    }
}
