using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Relay.Core.Configuration;

namespace Relay.Admin.ViewModels;

/// <summary>General settings tab ("Instellingen").</summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    [ObservableProperty] private string _serverName = "";
    [ObservableProperty] private int _maxMessageSizeMb = 35;
    [ObservableProperty] private int _authFailureLimit = 5;
    [ObservableProperty] private int _authFailureWindowMinutes = 10;
    [ObservableProperty] private int _lockoutMinutes = 15;
    [ObservableProperty] private int _sessionTimeoutSeconds = 300;
    [ObservableProperty] private string _retryScheduleText = "1, 5, 15, 60";
    [ObservableProperty] private int _maxRetryHours = 24;
    [ObservableProperty] private bool _sendNdr;
    [ObservableProperty] private int _maxParallelDeliveries = 4;
    [ObservableProperty] private string _defaultOutboundProfileId = "";
    [ObservableProperty] private int _retentionDays = 30;
    [ObservableProperty] private string _minimumLevel = "Information";
    [ObservableProperty] private bool _manageFirewall = true;
    [ObservableProperty] private string _firewallScope = "LocalSubnet";

    public void Load(RelayConfig config)
    {
        ServerName = config.ServerName;
        MaxMessageSizeMb = (int)Math.Round(config.Protection.MaxMessageSizeBytes / 1024d / 1024d);
        AuthFailureLimit = config.Protection.AuthFailureLimit;
        AuthFailureWindowMinutes = config.Protection.AuthFailureWindowMinutes;
        LockoutMinutes = config.Protection.LockoutMinutes;
        SessionTimeoutSeconds = config.Protection.SessionTimeoutSeconds;
        RetryScheduleText = string.Join(", ", config.Queue.RetryScheduleMinutes);
        MaxRetryHours = config.Queue.MaxRetryHours;
        SendNdr = config.Queue.SendNdr;
        MaxParallelDeliveries = config.Queue.MaxParallelDeliveries;
        DefaultOutboundProfileId = config.DefaultOutboundProfileId ?? "";
        RetentionDays = config.Logging.RetentionDays;
        MinimumLevel = config.Logging.MinimumLevel;
        ManageFirewall = config.Firewall.ManageFirewall;
        FirewallScope = config.Firewall.RemoteScope;
    }

    public void Apply(RelayConfig config)
    {
        config.ServerName = ServerName.Trim();
        config.Protection.MaxMessageSizeBytes = (int)Math.Clamp(MaxMessageSizeMb * 1024L * 1024L, 0, int.MaxValue);
        config.Protection.AuthFailureLimit = AuthFailureLimit;
        config.Protection.AuthFailureWindowMinutes = AuthFailureWindowMinutes;
        config.Protection.LockoutMinutes = LockoutMinutes;
        config.Protection.SessionTimeoutSeconds = SessionTimeoutSeconds;
        config.Queue.RetryScheduleMinutes = ParseSchedule(RetryScheduleText);
        config.Queue.MaxRetryHours = MaxRetryHours;
        config.Queue.SendNdr = SendNdr;
        config.Queue.MaxParallelDeliveries = MaxParallelDeliveries;
        config.DefaultOutboundProfileId = string.IsNullOrWhiteSpace(DefaultOutboundProfileId) ? null : DefaultOutboundProfileId;
        config.Logging.RetentionDays = RetentionDays;
        config.Logging.MinimumLevel = MinimumLevel;
        config.Firewall.ManageFirewall = ManageFirewall;
        config.Firewall.RemoteScope = FirewallScope.Trim();
    }

    /// <summary>"1, 5, 15, 60" → [1, 5, 15, 60]; invalid entries become 0 so the validator reports them.</summary>
    private static List<int> ParseSchedule(string text) =>
        (text ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(part => int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes) ? minutes : 0)
            .ToList();
}
