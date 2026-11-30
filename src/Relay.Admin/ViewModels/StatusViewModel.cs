using System.Collections.ObjectModel;
using System.IO;
using System.ServiceProcess;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging.Abstractions;
using Relay.Admin.Services;
using Relay.Core.Delivery;
using Relay.Core.Inbound;
using Relay.Core.Ipc;
using Relay.Core.Queue;

namespace Relay.Admin.ViewModels;

/// <summary>"Status" tab: service state, queue counters, listeners, profiles and the last 100 messages.</summary>
public sealed partial class StatusViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly DispatcherTimer _timer;
    private bool _refreshing;

    public StatusViewModel(MainViewModel main)
    {
        _main = main;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _timer.Tick += async (_, _) => await RefreshAsync();
    }

    [ObservableProperty] private string _serviceStatusText = "Onbekend";
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(StartServiceCommand), nameof(StopServiceCommand), nameof(RestartServiceCommand), nameof(SendTestMailCommand))]
    private ServiceControllerStatus? _serviceStatus;
    [ObservableProperty] private int _pendingCount;
    [ObservableProperty] private int _failedCount;
    [ObservableProperty] private int _inFlight;
    [ObservableProperty] private string _version = "";
    [ObservableProperty] private string _startedText = "";
    [ObservableProperty] private string? _configError;
    [ObservableProperty] private string _lastRefreshText = "";
    [ObservableProperty] private string? _connectionError;
    [ObservableProperty] private bool _isBusy;

    public ObservableCollection<ListenerStatus> Listeners { get; } = new();

    public ObservableCollection<ProfileHealth> Profiles { get; } = new();

    public ObservableCollection<BlockedIp> BlockedIps { get; } = new();

    public ObservableCollection<JournalEntry> Recent { get; } = new();

    public bool IsRunning => ServiceStatus == ServiceControllerStatus.Running;

    public void Start()
    {
        _ = RefreshAsync();
        _timer.Start();
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (_refreshing)
        {
            return;
        }

        _refreshing = true;
        try
        {
            ServiceStatus = ServiceManager.GetStatus();
            ServiceStatusText = ServiceManager.Describe(ServiceStatus);
            OnPropertyChanged(nameof(IsRunning));

            if (ServiceStatus == ServiceControllerStatus.Running)
            {
                await RefreshFromServiceAsync();
            }
            else
            {
                RefreshOffline();
            }

            LastRefreshText = $"Bijgewerkt om {DateTime.Now:HH:mm:ss}";
        }
        finally
        {
            _refreshing = false;
        }
    }

    private async Task RefreshFromServiceAsync()
    {
        var response = await _main.Pipe.SendAsync(AdminCommands.GetStatus, timeout: TimeSpan.FromSeconds(5));
        if (!response.Success)
        {
            ConnectionError = response.Error;
            return;
        }

        ConnectionError = null;
        var status = PipeFraming.FromElement<ServiceStatus>(response.Payload)!;
        PendingCount = status.PendingCount;
        FailedCount = status.FailedCount;
        InFlight = status.InFlight;
        Version = status.Version;
        StartedText = status.StartedUtc.ToLocalTime().ToString("dd-MM-yyyy HH:mm:ss");
        ConfigError = status.ConfigError;
        Replace(Listeners, status.Listeners);
        Replace(Profiles, status.Profiles);
        Replace(BlockedIps, status.BlockedIps);

        var recent = await _main.Pipe.SendAsync(AdminCommands.GetRecentMessages, new CountRequest { Count = 100 }, TimeSpan.FromSeconds(5));
        if (recent.Success)
        {
            Replace(Recent, PipeFraming.FromElement<List<JournalEntry>>(recent.Payload) ?? new());
        }
    }

    /// <summary>Service not running: read counters and the journal directly from disk.</summary>
    private void RefreshOffline()
    {
        ConnectionError = null;
        InFlight = 0;
        Version = "";
        StartedText = "";
        ConfigError = null;
        Listeners.Clear();
        Profiles.Clear();
        BlockedIps.Clear();

        var queueDir = _main.Paths.QueueDirectory;
        PendingCount = CountFiles(Path.Combine(queueDir, "pending"));
        FailedCount = CountFiles(Path.Combine(queueDir, "failed"));

        try
        {
            var journal = new MessageJournal(_main.Paths.JournalFile, NullLogger<MessageJournal>.Instance);
            journal.Load();
            Replace(Recent, journal.GetRecent(100));
        }
        catch (Exception)
        {
            Recent.Clear();
        }

        static int CountFiles(string directory) =>
            Directory.Exists(directory) ? Directory.EnumerateFiles(directory, "*.eml").Count() : 0;
    }

    private bool CanStart() => ServiceStatus is ServiceControllerStatus.Stopped;

    private bool CanStop() => ServiceStatus is ServiceControllerStatus.Running;

    [RelayCommand(CanExecute = nameof(CanStart))]
    private Task StartServiceAsync() => ControlAsync(ServiceManager.StartAsync, "gestart");

    [RelayCommand(CanExecute = nameof(CanStop))]
    private Task StopServiceAsync() => ControlAsync(ServiceManager.StopAsync, "gestopt");

    [RelayCommand(CanExecute = nameof(CanStop))]
    private Task RestartServiceAsync() => ControlAsync(ServiceManager.RestartAsync, "herstart");

    [RelayCommand(CanExecute = nameof(CanStop))]
    private void SendTestMail()
    {
        var dialog = new Relay.Admin.Dialogs.TestMailDialog(_main) { Owner = System.Windows.Application.Current.MainWindow };
        dialog.ShowDialog();
        _ = RefreshAsync();
    }

    [RelayCommand]
    private async Task UnblockAsync(BlockedIp? blocked)
    {
        if (blocked is null)
        {
            return;
        }

        var response = await _main.Pipe.SendAsync(AdminCommands.UnblockIp, new UnblockIpRequest { Address = blocked.Address });
        if (!response.Success)
        {
            Prompt.Error(response.Error ?? "Deblokkeren mislukt.");
        }

        await RefreshAsync();
    }

    private async Task ControlAsync(Func<Task> action, string verb)
    {
        IsBusy = true;
        try
        {
            await action();
            _main.StatusMessage = $"Service {verb}.";
        }
        catch (Exception ex)
        {
            Prompt.Error($"Service kon niet worden {verb}: {ex.Message}\n\nZie ook de Windows Event Log (bron 'Yellow Spring SMTP Relay') en het logbestand.");
        }
        finally
        {
            IsBusy = false;
            await RefreshAsync();
        }
    }

    private static void Replace<T>(ObservableCollection<T> target, IEnumerable<T> items)
    {
        target.Clear();
        foreach (var item in items)
        {
            target.Add(item);
        }
    }
}
