using System.Collections;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Relay.Admin.Infrastructure;
using Relay.Admin.Services;
using Relay.Core.Ipc;
using Relay.Core.Queue;

namespace Relay.Admin.ViewModels;

/// <summary>"Queue" tab: pending and failed messages, retry and delete.</summary>
public sealed partial class QueueViewModel : ObservableObject
{
    private readonly MainViewModel _main;

    public QueueViewModel(MainViewModel main)
    {
        _main = main;
    }

    public ObservableCollection<QueuedMessage> Items { get; } = new();

    public IReadOnlyList<Option<string>> Filters { get; } = new[]
    {
        new Option<string>("", "Alle berichten"),
        new Option<string>("Pending", "Alleen wachtrij"),
        new Option<string>("Failed", "Alleen mislukt"),
    };

    [ObservableProperty] private string _filter = "";
    [ObservableProperty] private string _message = "Klik op Vernieuwen om de queue te laden.";

    partial void OnFilterChanged(string value) => _ = RefreshAsync();

    [RelayCommand]
    public async Task RefreshAsync()
    {
        var response = await _main.Pipe.SendAsync(AdminCommands.GetQueue, new QueueRequest { State = string.IsNullOrEmpty(Filter) ? null : Filter },
            TimeSpan.FromSeconds(10));
        Items.Clear();
        if (!response.Success)
        {
            Message = "Queue niet beschikbaar: " + response.Error;
            return;
        }

        foreach (var item in PipeFraming.FromElement<List<QueuedMessage>>(response.Payload) ?? new())
        {
            Items.Add(item);
        }

        Message = $"{Items.Count} bericht(en) — bijgewerkt om {DateTime.Now:HH:mm:ss}";
    }

    [RelayCommand]
    private async Task RetryAsync(IList? selected)
    {
        var ids = Ids(selected);
        if (ids.Count == 0)
        {
            Prompt.Info("Selecteer eerst één of meer berichten.");
            return;
        }

        var response = await _main.Pipe.SendAsync(AdminCommands.RetryMessages, new IdListRequest { Ids = ids });
        Message = response.Success ? $"{PipeFraming.FromElement<int>(response.Payload)} bericht(en) opnieuw ingepland." : "Mislukt: " + response.Error;
        await RefreshAsync();
    }

    [RelayCommand]
    private async Task DeleteAsync(IList? selected)
    {
        var ids = Ids(selected);
        if (ids.Count == 0)
        {
            Prompt.Info("Selecteer eerst één of meer berichten.");
            return;
        }

        if (!Prompt.Confirm($"{ids.Count} bericht(en) definitief verwijderen? Dit kan niet ongedaan worden gemaakt."))
        {
            return;
        }

        var response = await _main.Pipe.SendAsync(AdminCommands.DeleteMessages, new IdListRequest { Ids = ids });
        Message = response.Success ? $"{PipeFraming.FromElement<int>(response.Payload)} bericht(en) verwijderd." : "Mislukt: " + response.Error;
        await RefreshAsync();
    }

    private static List<string> Ids(IList? selected) =>
        selected?.OfType<QueuedMessage>().Select(m => m.Id).ToList() ?? new List<string>();
}
