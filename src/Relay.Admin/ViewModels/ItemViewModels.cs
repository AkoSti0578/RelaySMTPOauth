using CommunityToolkit.Mvvm.ComponentModel;
using Relay.Core.Configuration;
using Relay.Core.Security;

namespace Relay.Admin.ViewModels;

/// <summary>Helpers for the multi-line "allowed senders" text boxes.</summary>
internal static class SenderText
{
    public static string Join(IEnumerable<string> patterns) => string.Join(Environment.NewLine, patterns);

    public static List<string> Split(string? text) =>
        (text ?? "").Split(new[] { '\r', '\n', ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(p => p.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    public static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

public sealed partial class ListenerItemViewModel : ObservableObject
{
    [ObservableProperty] private string _id = ListenerConfigFactory.NewId();
    [ObservableProperty, NotifyPropertyChangedFor(nameof(DisplayName))] private string _name = "Nieuwe listener";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(DisplayName))] private bool _enabled = true;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(DisplayName))] private string _bindAddress = "0.0.0.0";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(DisplayName))] private int _port = 25;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsTlsEnabled), nameof(IsStoreCertificate), nameof(IsPfxCertificate))] private TlsMode _tlsMode;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsStoreCertificate), nameof(IsPfxCertificate))] private CertificateSource _certificateSource;
    [ObservableProperty] private string? _certificateThumbprint;
    [ObservableProperty] private string? _pfxPath;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PfxPasswordState))] private string? _pfxPasswordProtected;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PfxPasswordState))] private string? _newPfxPassword;
    [ObservableProperty] private MinimumTlsVersion _minimumTlsVersion = MinimumTlsVersion.Tls12;
    [ObservableProperty] private bool _allowAuthWithoutTls;
    [ObservableProperty] private int _maxConnections = 50;

    public string DisplayName => $"{(Enabled ? "" : "(uit) ")}{Name} — {BindAddress}:{Port}";

    public bool IsTlsEnabled => TlsMode != TlsMode.None;

    public bool IsStoreCertificate => IsTlsEnabled && CertificateSource == CertificateSource.Store;

    public bool IsPfxCertificate => IsTlsEnabled && CertificateSource == CertificateSource.Pfx;

    public bool HasPendingSecret => !string.IsNullOrEmpty(NewPfxPassword);

    public string PfxPasswordState => !string.IsNullOrEmpty(NewPfxPassword) ? "wordt opgeslagen"
        : !string.IsNullOrEmpty(PfxPasswordProtected) ? "ingesteld" : "niet ingesteld";

    public static ListenerItemViewModel FromModel(ListenerConfig model) => new()
    {
        Id = model.Id,
        Name = model.Name,
        Enabled = model.Enabled,
        BindAddress = model.BindAddress,
        Port = model.Port,
        TlsMode = model.TlsMode,
        CertificateSource = model.CertificateSource,
        CertificateThumbprint = model.CertificateThumbprint,
        PfxPath = model.PfxPath,
        PfxPasswordProtected = model.PfxPasswordProtected,
        MinimumTlsVersion = model.MinimumTlsVersion,
        AllowAuthWithoutTls = model.AllowAuthWithoutTls,
        MaxConnections = model.MaxConnections,
    };

    public ListenerConfig ToModel(bool protectNewSecrets = true) => new()
    {
        Id = Id,
        Name = Name.Trim(),
        Enabled = Enabled,
        BindAddress = BindAddress.Trim(),
        Port = Port,
        TlsMode = TlsMode,
        CertificateSource = TlsMode == TlsMode.None ? CertificateSource.None : CertificateSource,
        CertificateThumbprint = SenderText.NullIfEmpty(CertificateLoader.NormalizeThumbprint(CertificateThumbprint)),
        PfxPath = SenderText.NullIfEmpty(PfxPath),
        PfxPasswordProtected = protectNewSecrets && !string.IsNullOrEmpty(NewPfxPassword) ? SecretProtector.Protect(NewPfxPassword) : PfxPasswordProtected,
        MinimumTlsVersion = MinimumTlsVersion,
        AllowAuthWithoutTls = AllowAuthWithoutTls,
        MaxConnections = MaxConnections,
    };

    /// <summary>After saving: the new secret is now stored in protected form.</summary>
    public void AcceptSaved(ListenerConfig saved)
    {
        PfxPasswordProtected = saved.PfxPasswordProtected;
        NewPfxPassword = null;
    }
}

public sealed partial class AccountItemViewModel : ObservableObject
{
    [ObservableProperty] private string _id = ListenerConfigFactory.NewId();
    [ObservableProperty, NotifyPropertyChangedFor(nameof(DisplayName))] private string _username = "nieuw-account";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PasswordState), nameof(DisplayName))] private string? _passwordHash;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(DisplayName))] private bool _enabled = true;
    [ObservableProperty] private string? _description;
    [ObservableProperty] private string _allowedSendersText = "";
    [ObservableProperty] private string _outboundProfileId = "";

    public string DisplayName => $"{(Enabled ? "" : "(uit) ")}{Username}{(string.IsNullOrEmpty(PasswordHash) ? " — geen wachtwoord" : "")}";

    public string PasswordState => string.IsNullOrEmpty(PasswordHash) ? "Niet ingesteld" : "Ingesteld (PBKDF2-hash)";

    public static AccountItemViewModel FromModel(RelayAccountConfig model) => new()
    {
        Id = model.Id,
        Username = model.Username,
        PasswordHash = model.PasswordHash,
        Enabled = model.Enabled,
        Description = model.Description,
        AllowedSendersText = SenderText.Join(model.AllowedSenders),
        OutboundProfileId = model.OutboundProfileId ?? "",
    };

    public RelayAccountConfig ToModel() => new()
    {
        Id = Id,
        Username = Username.Trim(),
        PasswordHash = PasswordHash,
        Enabled = Enabled,
        Description = SenderText.NullIfEmpty(Description),
        AllowedSenders = SenderText.Split(AllowedSendersText),
        OutboundProfileId = SenderText.NullIfEmpty(OutboundProfileId),
    };
}

public sealed partial class IpRuleItemViewModel : ObservableObject
{
    [ObservableProperty] private string _id = ListenerConfigFactory.NewId();
    [ObservableProperty, NotifyPropertyChangedFor(nameof(DisplayName))] private string _name = "Nieuwe regel";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(DisplayName))] private string _network = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(DisplayName))] private bool _enabled = true;
    [ObservableProperty] private string? _description;
    [ObservableProperty] private string _allowedSendersText = "";
    [ObservableProperty] private string _outboundProfileId = "";

    public string DisplayName => $"{(Enabled ? "" : "(uit) ")}{Name} — {Network}";

    public static IpRuleItemViewModel FromModel(IpRuleConfig model) => new()
    {
        Id = model.Id,
        Name = model.Name,
        Network = model.Network,
        Enabled = model.Enabled,
        Description = model.Description,
        AllowedSendersText = SenderText.Join(model.AllowedSenders),
        OutboundProfileId = model.OutboundProfileId ?? "",
    };

    public IpRuleConfig ToModel() => new()
    {
        Id = Id,
        Name = Name.Trim(),
        Network = Network.Trim(),
        Enabled = Enabled,
        Description = SenderText.NullIfEmpty(Description),
        AllowedSenders = SenderText.Split(AllowedSendersText),
        OutboundProfileId = SenderText.NullIfEmpty(OutboundProfileId),
    };
}

public sealed partial class ProfileItemViewModel : ObservableObject
{
    [ObservableProperty] private string _id = ListenerConfigFactory.NewId();
    [ObservableProperty, NotifyPropertyChangedFor(nameof(DisplayName))] private string _name = "Nieuw profiel";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(DisplayName))] private bool _enabled = true;
    [ObservableProperty] private string _tenantId = "";
    [ObservableProperty] private string _clientId = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(UsesCertificate), nameof(UsesSecret))] private OutboundAuthMethod _authMethod = OutboundAuthMethod.Certificate;
    [ObservableProperty] private string? _certificateThumbprint;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SecretState))] private string? _clientSecretProtected;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SecretState))] private string? _newClientSecret;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(DisplayName))] private string _sendingMailbox = "";
    [ObservableProperty] private SenderMode _senderMode = SenderMode.Rewrite;
    [ObservableProperty] private int _maxMessagesPerMinute = 30;
    [ObservableProperty] private string _failoverProfileId = "";
    [ObservableProperty] private string _smtpHost = OutboundProfileConfig.DefaultSmtpHost;
    [ObservableProperty] private int _smtpPort = OutboundProfileConfig.DefaultSmtpPort;

    public string DisplayName => $"{(Enabled ? "" : "(uit) ")}{Name} — {SendingMailbox}";

    public bool UsesCertificate => AuthMethod == OutboundAuthMethod.Certificate;

    public bool UsesSecret => AuthMethod == OutboundAuthMethod.ClientSecret;

    public bool HasPendingSecret => !string.IsNullOrEmpty(NewClientSecret);

    public string SecretState => !string.IsNullOrEmpty(NewClientSecret) ? "wordt opgeslagen"
        : !string.IsNullOrEmpty(ClientSecretProtected) ? "ingesteld (versleuteld met DPAPI)" : "niet ingesteld";

    public static ProfileItemViewModel FromModel(OutboundProfileConfig model) => new()
    {
        Id = model.Id,
        Name = model.Name,
        Enabled = model.Enabled,
        TenantId = model.TenantId,
        ClientId = model.ClientId,
        AuthMethod = model.AuthMethod,
        CertificateThumbprint = model.CertificateThumbprint,
        ClientSecretProtected = model.ClientSecretProtected,
        SendingMailbox = model.SendingMailbox,
        SenderMode = model.SenderMode,
        MaxMessagesPerMinute = model.MaxMessagesPerMinute,
        FailoverProfileId = model.FailoverProfileId ?? "",
        SmtpHost = model.SmtpHost,
        SmtpPort = model.SmtpPort,
    };

    public OutboundProfileConfig ToModel(bool protectNewSecrets = true) => new()
    {
        Id = Id,
        Name = Name.Trim(),
        Enabled = Enabled,
        TenantId = TenantId.Trim(),
        ClientId = ClientId.Trim(),
        AuthMethod = AuthMethod,
        CertificateThumbprint = SenderText.NullIfEmpty(CertificateLoader.NormalizeThumbprint(CertificateThumbprint)),
        ClientSecretProtected = protectNewSecrets && !string.IsNullOrEmpty(NewClientSecret) ? SecretProtector.Protect(NewClientSecret) : ClientSecretProtected,
        SendingMailbox = SendingMailbox.Trim(),
        SenderMode = SenderMode,
        MaxMessagesPerMinute = MaxMessagesPerMinute,
        FailoverProfileId = SenderText.NullIfEmpty(FailoverProfileId),
        SmtpHost = SmtpHost,
        SmtpPort = SmtpPort,
    };

    public void AcceptSaved(OutboundProfileConfig saved)
    {
        ClientSecretProtected = saved.ClientSecretProtected;
        NewClientSecret = null;
    }
}

internal static class ListenerConfigFactory
{
    public static string NewId() => Guid.NewGuid().ToString("N");
}

/// <summary>Entry in a profile selection combo box ("" = default profile / none).</summary>
public sealed partial class ProfileChoice : ObservableObject
{
    public ProfileChoice(string id, string label)
    {
        Id = id;
        _label = label;
    }

    public string Id { get; }

    [ObservableProperty] private string _label;
}
