using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.ServiceProcess;
using System.Text;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32;
using Relay.Admin.Infrastructure;
using Relay.Admin.Services;
using Relay.Core.Configuration;
using Relay.Core.Ipc;
using Relay.Core.Outbound;
using Relay.Core.Platform;
using Relay.Core.Security;

namespace Relay.Admin.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private readonly DispatcherTimer _dirtyTimer;
    private RelayConfig _loaded = new();
    private string _savedSnapshot = "";

    public MainViewModel()
    {
        Paths = RelayPaths.Default();
        Store = new ConfigStore(Paths.ConfigFile);
        Pipe = new AdminPipeClient();
        Settings = new SettingsViewModel();
        Status = new StatusViewModel(this);
        Queue = new QueueViewModel(this);
        Logs = new LogsViewModel(this);

        Profiles.CollectionChanged += (_, e) =>
        {
            if (e.NewItems is not null)
            {
                foreach (ProfileItemViewModel item in e.NewItems)
                {
                    item.PropertyChanged += OnProfilePropertyChanged;
                }
            }

            SyncProfileChoices();
        };

        _dirtyTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _dirtyTimer.Tick += (_, _) => UpdateDirty();
    }

    public RelayPaths Paths { get; }

    public ConfigStore Store { get; }

    public AdminPipeClient Pipe { get; }

    public SettingsViewModel Settings { get; }

    public StatusViewModel Status { get; }

    public QueueViewModel Queue { get; }

    public LogsViewModel Logs { get; }

    public ObservableCollection<ListenerItemViewModel> Listeners { get; } = new();

    public ObservableCollection<AccountItemViewModel> Accounts { get; } = new();

    public ObservableCollection<IpRuleItemViewModel> IpRules { get; } = new();

    public ObservableCollection<ProfileItemViewModel> Profiles { get; } = new();

    /// <summary>Profile choice for accounts / IP rules ("" = default profile).</summary>
    public ObservableCollection<ProfileChoice> ProfileChoices { get; } = new() { new ProfileChoice("", "(standaardprofiel)") };

    /// <summary>Failover choice for profiles ("" = none).</summary>
    public ObservableCollection<ProfileChoice> FailoverChoices { get; } = new() { new ProfileChoice("", "(geen failover)") };

    /// <summary>Default profile choice in settings ("" = none).</summary>
    public ObservableCollection<ProfileChoice> DefaultProfileChoices { get; } = new() { new ProfileChoice("", "(geen)") };

    public ObservableCollection<CertificateInfo> Certificates { get; } = new();

    public IReadOnlyList<Option<TlsMode>> TlsModes { get; } = Labels.Options<TlsMode>();

    public IReadOnlyList<Option<CertificateSource>> CertificateSources { get; } =
        Labels.Options<CertificateSource>().Where(o => o.Value != CertificateSource.None).ToList();

    public IReadOnlyList<Option<MinimumTlsVersion>> TlsVersions { get; } = Labels.Options<MinimumTlsVersion>();

    public IReadOnlyList<Option<OutboundAuthMethod>> AuthMethods { get; } = Labels.Options<OutboundAuthMethod>();

    public IReadOnlyList<Option<SenderMode>> SenderModes { get; } = Labels.Options<SenderMode>();

    public IReadOnlyList<Option<string>> LogLevels { get; } = Labels.LogLevels;

    [ObservableProperty] private ListenerItemViewModel? _selectedListener;
    [ObservableProperty] private AccountItemViewModel? _selectedAccount;
    [ObservableProperty] private IpRuleItemViewModel? _selectedIpRule;
    [ObservableProperty] private ProfileItemViewModel? _selectedProfile;
    [ObservableProperty] private bool _isDirty;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _statusMessage = "";

    public string ConfigPath => Paths.ConfigFile;

    public void Initialize()
    {
        RefreshCertificates();
        try
        {
            Paths.EnsureDirectories();
            LoadIntoViewModels(Store.LoadOrCreate());
            MarkSaved();
            StatusMessage = $"Configuratie geladen uit {Paths.ConfigFile}";
        }
        catch (Exception ex)
        {
            Prompt.Error($"De configuratie kon niet worden geladen:\n{ex.Message}\n\nEr wordt een lege configuratie getoond; opslaan overschrijft het bestand.");
            LoadIntoViewModels(DefaultConfig.Create());
        }

        _dirtyTimer.Start();
        Status.Start();
        Logs.RefreshFiles();
    }

    /// <summary>Builds the configuration from the editors. New secrets are only encrypted when requested.</summary>
    public RelayConfig BuildConfig(bool protectNewSecrets = true)
    {
        var config = ConfigSerializer.Clone(_loaded);
        config.Listeners = Listeners.Select(l => l.ToModel(protectNewSecrets)).ToList();
        config.Accounts = Accounts.Select(a => a.ToModel()).ToList();
        config.IpRules = IpRules.Select(r => r.ToModel()).ToList();
        config.OutboundProfiles = Profiles.Select(p => p.ToModel(protectNewSecrets)).ToList();
        Settings.Apply(config);
        return config;
    }

    /// <summary>Asks to save pending changes; returns false when closing must be cancelled.</summary>
    public async Task<bool> ConfirmDiscardOrSaveAsync()
    {
        UpdateDirty();
        if (!IsDirty)
        {
            return true;
        }

        return Prompt.AskYesNoCancel("Er zijn niet-opgeslagen wijzigingen. Wilt u deze opslaan?") switch
        {
            true => await SaveInternalAsync(),
            false => true,
            null => false,
        };
    }

    [RelayCommand]
    private async Task SaveAsync() => await SaveInternalAsync();

    private async Task<bool> SaveInternalAsync()
    {
        var config = BuildConfig();
        var issues = ConfigValidator.Validate(config);
        if (ConfigValidator.HasErrors(issues))
        {
            Prompt.Report("Configuratie bevat fouten", "De configuratie is niet opgeslagen. Los eerst deze fouten op:\n\n" +
                                                         string.Join("\n", issues.Select(i => "• " + i)));
            return false;
        }

        if (!FirewallRule.IsValidScope(config.Firewall.RemoteScope))
        {
            Prompt.Warning("Het firewall-bereik is ongeldig. Gebruik bijvoorbeeld 'LocalSubnet' of '10.0.0.0/8,192.168.1.0/24'.");
            return false;
        }

        var warnings = issues.Where(i => i.Severity == IssueSeverity.Warning).ToList();
        if (warnings.Count > 0 && !Prompt.Confirm("Let op:\n\n" + string.Join("\n", warnings.Select(w => "• " + w.Message)) + "\n\nToch opslaan?"))
        {
            return false;
        }

        IsBusy = true;
        try
        {
            Store.Save(config);
            foreach (var listener in Listeners)
            {
                listener.AcceptSaved(config.Listeners.First(l => l.Id == listener.Id));
            }

            foreach (var profile in Profiles)
            {
                profile.AcceptSaved(config.OutboundProfiles.First(p => p.Id == profile.Id));
            }

            _loaded = config;
            MarkSaved();

            var messages = new List<string> { $"Opgeslagen om {DateTime.Now:HH:mm:ss}." };
            try
            {
                messages.Add(await FirewallRule.SyncAsync(config));
            }
            catch (Exception ex)
            {
                messages.Add("Firewall niet bijgewerkt: " + ex.Message);
            }

            if (ServiceManager.GetStatus() == ServiceControllerStatus.Running)
            {
                var response = await Pipe.SendAsync(AdminCommands.ReloadConfig, timeout: TimeSpan.FromSeconds(15));
                messages.Add(response.Success ? "Service heeft de configuratie herladen." : "Service: " + response.Error);
            }
            else
            {
                messages.Add("Service is niet actief; de configuratie wordt bij de volgende start geladen.");
            }

            StatusMessage = string.Join(" ", messages);
            return true;
        }
        catch (Exception ex)
        {
            Prompt.Error("Opslaan mislukt: " + ex.Message);
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void Revert()
    {
        if (IsDirty && !Prompt.Confirm("Alle niet-opgeslagen wijzigingen ongedaan maken?"))
        {
            return;
        }

        try
        {
            LoadIntoViewModels(Store.LoadOrCreate());
            MarkSaved();
            StatusMessage = "Configuratie opnieuw geladen.";
        }
        catch (Exception ex)
        {
            Prompt.Error("Laden mislukt: " + ex.Message);
        }
    }

    [RelayCommand]
    private void Export()
    {
        var dialog = new SaveFileDialog
        {
            Title = "Configuratie exporteren (zonder geheimen)",
            Filter = "JSON-bestand (*.json)|*.json",
            FileName = $"yellowspring-smtp-relay-{Environment.MachineName.ToLowerInvariant()}.json",
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var exported = ConfigSerializer.StripSecrets(BuildConfig(protectNewSecrets: false));
        File.WriteAllText(dialog.FileName, ConfigSerializer.Serialize(exported), Encoding.UTF8);
        StatusMessage = $"Geëxporteerd naar {dialog.FileName} (zonder client secrets, PFX-wachtwoorden en wachtwoord-hashes).";
    }

    [RelayCommand]
    private void Import()
    {
        var dialog = new OpenFileDialog { Title = "Configuratie importeren", Filter = "JSON-bestand (*.json)|*.json" };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            var imported = ConfigSerializer.Deserialize(File.ReadAllText(dialog.FileName));
            if (!Prompt.Confirm("De huidige instellingen worden vervangen door de geïmporteerde configuratie " +
                                 "(geheimen van bestaande items met hetzelfde ID blijven behouden). Doorgaan?"))
            {
                return;
            }

            var merged = ConfigSerializer.MergeImport(BuildConfig(protectNewSecrets: false), imported);
            LoadIntoViewModels(merged);
            UpdateDirty();
            Prompt.Info("Configuratie geïmporteerd. Controleer wachtwoorden van relay-accounts, client secrets en certificaten, en klik daarna op Opslaan.");
        }
        catch (Exception ex)
        {
            Prompt.Error("Importeren mislukt: " + ex.Message);
        }
    }

    // ---- Listeners ----

    [RelayCommand]
    private void AddListener()
    {
        var item = new ListenerItemViewModel { Name = "Nieuwe listener", Port = 2525 };
        Listeners.Add(item);
        SelectedListener = item;
    }

    [RelayCommand]
    private void RemoveListener()
    {
        if (SelectedListener is { } item && Prompt.Confirm($"Listener '{item.Name}' verwijderen?"))
        {
            Listeners.Remove(item);
        }
    }

    [RelayCommand]
    private void BrowsePfx()
    {
        if (SelectedListener is null)
        {
            return;
        }

        var dialog = new OpenFileDialog { Title = "PFX-bestand kiezen", Filter = "PFX-bestand (*.pfx;*.p12)|*.pfx;*.p12" };
        if (dialog.ShowDialog() == true)
        {
            SelectedListener.PfxPath = dialog.FileName;
        }
    }

    [RelayCommand]
    private void GrantListenerKey() => GrantKey(SelectedListener?.CertificateThumbprint);

    // ---- Accounts ----

    [RelayCommand]
    private void AddAccount()
    {
        var item = new AccountItemViewModel { Username = "nieuw-account" };
        Accounts.Add(item);
        SelectedAccount = item;
        SetPassword();
    }

    [RelayCommand]
    private void RemoveAccount()
    {
        if (SelectedAccount is { } item && Prompt.Confirm($"Relay-account '{item.Username}' verwijderen?"))
        {
            Accounts.Remove(item);
        }
    }

    [RelayCommand]
    private void SetPassword()
    {
        if (SelectedAccount is null)
        {
            return;
        }

        var dialog = new Relay.Admin.Dialogs.PasswordDialog(SelectedAccount.Username) { Owner = System.Windows.Application.Current.MainWindow };
        if (dialog.ShowDialog() == true && dialog.Password is { Length: > 0 } password)
        {
            SelectedAccount.PasswordHash = PasswordHasher.Hash(password);
            StatusMessage = $"Wachtwoord voor '{SelectedAccount.Username}' ingesteld; klik Opslaan om het te bewaren.";
        }
    }

    // ---- IP rules ----

    [RelayCommand]
    private void AddIpRule()
    {
        var item = new IpRuleItemViewModel { Name = "Nieuwe regel", Network = "192.168.1.0/24" };
        IpRules.Add(item);
        SelectedIpRule = item;
    }

    [RelayCommand]
    private void RemoveIpRule()
    {
        if (SelectedIpRule is { } item && Prompt.Confirm($"IP-regel '{item.Name}' verwijderen?"))
        {
            IpRules.Remove(item);
        }
    }

    // ---- Profiles ----

    [RelayCommand]
    private void AddProfile()
    {
        var item = new ProfileItemViewModel { Name = "Nieuw profiel" };
        Profiles.Add(item);
        SelectedProfile = item;
        if (Profiles.Count == 1)
        {
            Settings.DefaultOutboundProfileId = item.Id;
        }
    }

    [RelayCommand]
    private void RemoveProfile()
    {
        if (SelectedProfile is not { } item || !Prompt.Confirm($"Outbound-profiel '{item.Name}' verwijderen?"))
        {
            return;
        }

        Profiles.Remove(item);
        foreach (var account in Accounts.Where(a => a.OutboundProfileId == item.Id))
        {
            account.OutboundProfileId = "";
        }

        foreach (var rule in IpRules.Where(r => r.OutboundProfileId == item.Id))
        {
            rule.OutboundProfileId = "";
        }

        foreach (var profile in Profiles.Where(p => p.FailoverProfileId == item.Id))
        {
            profile.FailoverProfileId = "";
        }

        if (Settings.DefaultOutboundProfileId == item.Id)
        {
            Settings.DefaultOutboundProfileId = "";
        }
    }

    [RelayCommand]
    private void GrantProfileKey() => GrantKey(SelectedProfile?.CertificateThumbprint);

    [RelayCommand]
    private void RefreshCertificates()
    {
        Certificates.Clear();
        try
        {
            foreach (var certificate in CertificateLoader.ListMachineCertificates())
            {
                Certificates.Add(certificate);
            }
        }
        catch (Exception ex)
        {
            StatusMessage = "Certificaten konden niet worden gelezen: " + ex.Message;
        }
    }

    [RelayCommand]
    private async Task TestOAuthAsync()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        var profile = SelectedProfile.ToModel();
        IsBusy = true;
        StatusMessage = $"Test OAuth voor '{profile.Name}' wordt uitgevoerd…";
        try
        {
            OAuthTestResult? result;
            string context;
            if (ServiceManager.GetStatus() == ServiceControllerStatus.Running)
            {
                context = "Uitgevoerd door de service (met de rechten van het service-account).";
                result = await Pipe.SendAsync<OAuthTestResult>(AdminCommands.TestOAuth, new TestOAuthRequest { Profile = profile },
                    TimeSpan.FromSeconds(120));
            }
            else
            {
                context = "De service is niet actief: de test is uitgevoerd vanuit de beheertool (als beheerder). " +
                          "Of het service-account bij de private key kan, is daarom niet getest.";
                var tokens = new MsalTokenProvider(NullLogger<MsalTokenProvider>.Instance);
                var tester = new OAuthTester(tokens, new ExoSmtpSender(tokens, new SmtpTransportOptions(), NullLogger<ExoSmtpSender>.Instance));
                result = await tester.TestAsync(profile, CancellationToken.None);
            }

            if (result is null)
            {
                Prompt.Error("Geen resultaat ontvangen.");
                return;
            }

            var text = new StringBuilder();
            text.AppendLine(result.Success ? "GESLAAGD" : "MISLUKT");
            text.AppendLine(result.Summary);
            text.AppendLine();
            foreach (var step in result.Steps)
            {
                text.AppendLine($"{(step.Success ? "✔" : "✘")} {step.Name}: {step.Detail}");
            }

            text.AppendLine();
            text.AppendLine(context);
            StatusMessage = result.Success ? $"Test OAuth geslaagd voor '{profile.Name}'." : $"Test OAuth mislukt voor '{profile.Name}'.";
            Prompt.Report($"Test OAuth — {profile.Name}", text.ToString());
        }
        catch (Exception ex)
        {
            Prompt.Error("Test OAuth mislukt: " + ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void GrantKey(string? thumbprint)
    {
        try
        {
            var result = CertificatePermissions.GrantReadToService(thumbprint);
            StatusMessage = result;
            Prompt.Info(result);
        }
        catch (Exception ex)
        {
            Prompt.Error("Rechten toekennen mislukt: " + ex.Message);
        }
    }

    private void LoadIntoViewModels(RelayConfig config)
    {
        _loaded = config;
        Listeners.Clear();
        foreach (var listener in config.Listeners)
        {
            Listeners.Add(ListenerItemViewModel.FromModel(listener));
        }

        Profiles.Clear();
        foreach (var profile in config.OutboundProfiles)
        {
            Profiles.Add(ProfileItemViewModel.FromModel(profile));
        }

        Accounts.Clear();
        foreach (var account in config.Accounts)
        {
            Accounts.Add(AccountItemViewModel.FromModel(account));
        }

        IpRules.Clear();
        foreach (var rule in config.IpRules)
        {
            IpRules.Add(IpRuleItemViewModel.FromModel(rule));
        }

        SyncProfileChoices();
        Settings.Load(config);

        SelectedListener = Listeners.FirstOrDefault();
        SelectedAccount = Accounts.FirstOrDefault();
        SelectedIpRule = IpRules.FirstOrDefault();
        SelectedProfile = Profiles.FirstOrDefault();
    }

    private void MarkSaved()
    {
        _savedSnapshot = ConfigSerializer.Serialize(BuildConfig(protectNewSecrets: false));
        IsDirty = false;
    }

    private void UpdateDirty()
    {
        var pendingSecrets = Listeners.Any(l => l.HasPendingSecret) || Profiles.Any(p => p.HasPendingSecret);
        IsDirty = pendingSecrets || ConfigSerializer.Serialize(BuildConfig(protectNewSecrets: false)) != _savedSnapshot;
    }

    private void OnProfilePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ProfileItemViewModel.Name) or nameof(ProfileItemViewModel.SendingMailbox))
        {
            SyncProfileChoices();
        }
    }

    /// <summary>
    /// Updates the profile combo box sources in place (clearing them would reset the bound selections).
    /// </summary>
    private void SyncProfileChoices()
    {
        Sync(ProfileChoices);
        Sync(FailoverChoices);
        Sync(DefaultProfileChoices);

        void Sync(ObservableCollection<ProfileChoice> choices)
        {
            foreach (var stale in choices.Skip(1).Where(c => Profiles.All(p => p.Id != c.Id)).ToList())
            {
                choices.Remove(stale);
            }

            foreach (var profile in Profiles)
            {
                var label = $"{profile.Name} ({profile.SendingMailbox})";
                var existing = choices.FirstOrDefault(c => c.Id == profile.Id);
                if (existing is null)
                {
                    choices.Add(new ProfileChoice(profile.Id, label));
                }
                else
                {
                    existing.Label = label;
                }
            }
        }
    }
}
