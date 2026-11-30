using Relay.Core.Configuration;
using Relay.Core.Security;

namespace Relay.Tests.Unit;

public class ConfigTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "relay-config-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, true);
        }
    }

    [Fact]
    public void Default_config_is_created_and_valid()
    {
        var store = new ConfigStore(Path.Combine(_dir, "config.json"));
        var config = store.LoadOrCreate();

        Assert.True(store.Exists);
        Assert.Equal(new[] { 25, 587 }, config.Listeners.Select(l => l.Port));
        Assert.False(ConfigValidator.HasErrors(ConfigValidator.Validate(config)));
        Assert.Equal(35 * 1024 * 1024, config.Protection.MaxMessageSizeBytes);
        Assert.Equal(new[] { 1, 5, 15, 60 }, config.Queue.RetryScheduleMinutes);
        Assert.Equal(30, config.Logging.RetentionDays);
    }

    [Fact]
    public void Roundtrip_preserves_values_and_uses_readable_enums()
    {
        var store = new ConfigStore(Path.Combine(_dir, "config.json"));
        var config = SampleConfig();
        store.Save(config);

        var json = File.ReadAllText(store.Path);
        Assert.Contains("\"tlsMode\": \"StartTlsRequired\"", json);
        Assert.Contains("\"senderMode\": \"Rewrite\"", json);

        var loaded = store.Load();
        Assert.Equal(config.Accounts[0].PasswordHash, loaded.Accounts[0].PasswordHash);
        Assert.Equal(config.OutboundProfiles[0].ClientSecretProtected, loaded.OutboundProfiles[0].ClientSecretProtected);
        Assert.Equal(TlsMode.StartTlsRequired, loaded.Listeners[0].TlsMode);
    }

    [Fact]
    public void Export_strips_secrets_and_import_keeps_existing_secrets()
    {
        var current = SampleConfig();
        var exported = ConfigSerializer.StripSecrets(current);
        var json = ConfigSerializer.Serialize(exported);

        Assert.DoesNotContain("passwordHash", json);
        Assert.DoesNotContain("clientSecretProtected", json);
        Assert.DoesNotContain("pfxPasswordProtected", json);

        var imported = ConfigSerializer.Deserialize(json);
        imported.Accounts.Add(new RelayAccountConfig { Username = "nieuw" });
        var merged = ConfigSerializer.MergeImport(current, imported);

        Assert.Equal(current.Accounts[0].PasswordHash, merged.Accounts[0].PasswordHash);
        Assert.Null(merged.Accounts[1].PasswordHash);
        Assert.Equal(current.OutboundProfiles[0].ClientSecretProtected, merged.OutboundProfiles[0].ClientSecretProtected);
    }

    [Fact]
    public void Validator_reports_common_mistakes()
    {
        var config = SampleConfig();
        config.Listeners.Add(new ListenerConfig { Name = "dubbel", Port = 587, TlsMode = TlsMode.None });
        config.Listeners.Add(new ListenerConfig { Name = "tls zonder cert", Port = 465, TlsMode = TlsMode.ImplicitTls });
        config.IpRules.Add(new IpRuleConfig { Name = "fout", Network = "192.168.1.0/40" });
        config.Accounts.Add(new RelayAccountConfig { Username = "SCANNER", AllowedSenders = { "geen-adres" } });
        config.OutboundProfiles[0].ClientId = "geen-guid";
        config.OutboundProfiles[0].FailoverProfileId = config.OutboundProfiles[0].Id;

        var errors = ConfigValidator.Validate(config).Where(i => i.Severity == IssueSeverity.Error).Select(i => i.Message).ToList();

        Assert.Contains(errors, e => e.Contains("wordt al door een andere listener gebruikt"));
        Assert.Contains(errors, e => e.Contains("TLS vereist een certificaat"));
        Assert.Contains(errors, e => e.Contains("geen geldig IP-adres of CIDR"));
        Assert.Contains(errors, e => e.Contains("komt meerdere keren voor"));
        Assert.Contains(errors, e => e.Contains("ongeldig afzenderpatroon"));
        Assert.Contains(errors, e => e.Contains("Client ID moet een GUID"));
        Assert.Contains(errors, e => e.Contains("eigen failover"));
    }

    [Fact]
    public void Validator_warns_about_open_relay_and_high_rate()
    {
        var config = SampleConfig();
        config.IpRules.Add(new IpRuleConfig { Name = "alles", Network = "0.0.0.0/0" });
        config.OutboundProfiles[0].MaxMessagesPerMinute = 100;
        var warnings = ConfigValidator.Validate(config).Where(i => i.Severity == IssueSeverity.Warning).Select(i => i.Message).ToList();
        Assert.Contains(warnings, w => w.Contains("open relay"));
        Assert.Contains(warnings, w => w.Contains("30 berichten per minuut"));
    }

    private static RelayConfig SampleConfig()
    {
        var profile = new OutboundProfileConfig
        {
            Name = "Klant",
            TenantId = "klant.onmicrosoft.com",
            ClientId = Guid.NewGuid().ToString(),
            AuthMethod = OutboundAuthMethod.ClientSecret,
            ClientSecretProtected = SecretProtector.Protect("secret"),
            SendingMailbox = "relay@klant.nl",
        };

        return new RelayConfig
        {
            Listeners =
            {
                new ListenerConfig
                {
                    Name = "Submission", Port = 587, TlsMode = TlsMode.StartTlsRequired, CertificateSource = CertificateSource.Pfx,
                    PfxPath = "c:\\cert.pfx", PfxPasswordProtected = SecretProtector.Protect("pfx"),
                },
            },
            Accounts = { new RelayAccountConfig { Username = "scanner", PasswordHash = PasswordHasher.Hash("pw", 1000), AllowedSenders = { "*@klant.nl" } } },
            IpRules = { new IpRuleConfig { Name = "Printers", Network = "192.168.10.0/24" } },
            OutboundProfiles = { profile },
            DefaultOutboundProfileId = profile.Id,
        };
    }
}
