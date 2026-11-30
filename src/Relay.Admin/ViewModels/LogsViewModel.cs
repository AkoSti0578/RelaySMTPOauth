using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Relay.Admin.Services;

namespace Relay.Admin.ViewModels;

/// <summary>"Logs" tab: shows the tail of a log file from %ProgramData%\Yellow Spring SMTP Relay\logs.</summary>
public sealed partial class LogsViewModel : ObservableObject
{
    private const int MaxLines = 3000;
    private readonly MainViewModel _main;

    public LogsViewModel(MainViewModel main)
    {
        _main = main;
    }

    public ObservableCollection<string> Files { get; } = new();

    [ObservableProperty] private string? _selectedFile;
    [ObservableProperty] private string _content = "";
    [ObservableProperty] private string _filterText = "";
    [ObservableProperty] private string _info = "";

    partial void OnSelectedFileChanged(string? value) => LoadContent();

    partial void OnFilterTextChanged(string value) => LoadContent();

    [RelayCommand]
    public void RefreshFiles()
    {
        var selected = SelectedFile;
        Files.Clear();
        if (Directory.Exists(_main.Paths.LogDirectory))
        {
            foreach (var file in new DirectoryInfo(_main.Paths.LogDirectory).GetFiles("*.log").OrderByDescending(f => f.LastWriteTime))
            {
                Files.Add(file.Name);
            }
        }

        SelectedFile = selected is not null && Files.Contains(selected) ? selected : Files.FirstOrDefault();
        LoadContent();
    }

    [RelayCommand]
    private void OpenFolder()
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", _main.Paths.LogDirectory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Prompt.Error(ex.Message);
        }
    }

    private void LoadContent()
    {
        if (SelectedFile is null)
        {
            Content = "";
            Info = "Geen logbestanden gevonden.";
            return;
        }

        try
        {
            var path = Path.Combine(_main.Paths.LogDirectory, SelectedFile);
            var lines = new Queue<string>();
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream))
            {
                while (reader.ReadLine() is { } line)
                {
                    if (FilterText.Length > 0 && !line.Contains(FilterText, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    lines.Enqueue(line);
                    if (lines.Count > MaxLines)
                    {
                        lines.Dequeue();
                    }
                }
            }

            Content = string.Join(Environment.NewLine, lines);
            Info = $"{lines.Count} regel(s) getoond (maximaal de laatste {MaxLines}).";
        }
        catch (Exception ex)
        {
            Content = "";
            Info = "Kan logbestand niet lezen: " + ex.Message;
        }
    }
}
