using Microsoft.Extensions.Logging;

namespace Relay.Core.Configuration;

public interface IRelayConfigProvider
{
    /// <summary>The active configuration. Treat as read-only; it is replaced as a whole on reload.</summary>
    RelayConfig Current { get; }

    /// <summary>Raised after a new configuration became active.</summary>
    event EventHandler<RelayConfig>? Changed;
}

/// <summary>In-memory provider (tests, tooling).</summary>
public sealed class StaticConfigProvider : IRelayConfigProvider
{
    private RelayConfig _current;

    public StaticConfigProvider(RelayConfig config)
    {
        _current = config;
    }

    public RelayConfig Current => Volatile.Read(ref _current);

    public event EventHandler<RelayConfig>? Changed;

    public void Update(RelayConfig config)
    {
        Volatile.Write(ref _current, config);
        Changed?.Invoke(this, config);
    }
}

/// <summary>
/// Loads config.json and reloads it when the file changes (FileSystemWatcher) or when
/// <see cref="Reload"/> is called via the admin pipe. An invalid file is rejected and the
/// previous configuration stays active.
/// </summary>
public sealed class FileConfigProvider : IRelayConfigProvider, IDisposable
{
    private readonly ConfigStore _store;
    private readonly ILogger<FileConfigProvider> _logger;
    private readonly object _reloadLock = new();
    private FileSystemWatcher? _watcher;
    private Timer? _debounce;
    private RelayConfig _current;

    public FileConfigProvider(ConfigStore store, ILogger<FileConfigProvider> logger)
    {
        _store = store;
        _logger = logger;
        _current = store.LoadOrCreate();
        LogIssues(ConfigValidator.Validate(_current));
    }

    public RelayConfig Current => Volatile.Read(ref _current);

    public event EventHandler<RelayConfig>? Changed;

    /// <summary>Last reload error, shown in the admin tool.</summary>
    public string? LastError { get; private set; }

    public DateTimeOffset LoadedAt { get; private set; } = DateTimeOffset.Now;

    public void StartWatching()
    {
        var directory = Path.GetDirectoryName(_store.Path)!;
        _debounce = new Timer(_ => Reload(), null, Timeout.Infinite, Timeout.Infinite);
        _watcher = new FileSystemWatcher(directory, Path.GetFileName(_store.Path))
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
        };
        _watcher.Changed += OnFileEvent;
        _watcher.Created += OnFileEvent;
        _watcher.Renamed += OnFileEvent;
        _watcher.EnableRaisingEvents = true;
    }

    /// <summary>Reloads config.json. Returns false (and keeps the old config) when it is invalid.</summary>
    public bool Reload()
    {
        lock (_reloadLock)
        {
            RelayConfig loaded;
            try
            {
                loaded = _store.Load();
            }
            catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or InvalidDataException or UnauthorizedAccessException)
            {
                LastError = "Configuratie kon niet worden gelezen: " + ex.Message;
                _logger.LogError(ex, "Configuratie herladen mislukt; vorige configuratie blijft actief");
                return false;
            }

            var issues = ConfigValidator.Validate(loaded);
            if (ConfigValidator.HasErrors(issues))
            {
                LastError = "Configuratie bevat fouten: " + string.Join(" ", issues.Where(i => i.Severity == IssueSeverity.Error).Select(i => i.Message));
                _logger.LogError("Configuratie herladen geweigerd: {Errors}", LastError);
                return false;
            }

            LogIssues(issues);
            Volatile.Write(ref _current, loaded);
            LastError = null;
            LoadedAt = DateTimeOffset.Now;
            _logger.LogInformation("Configuratie herladen");
        }

        Changed?.Invoke(this, Current);
        return true;
    }

    public void Dispose()
    {
        _watcher?.Dispose();
        _debounce?.Dispose();
    }

    private void OnFileEvent(object sender, FileSystemEventArgs e) =>
        // Debounce: editors and our own atomic save raise several events.
        _debounce?.Change(TimeSpan.FromMilliseconds(750), Timeout.InfiniteTimeSpan);

    private void LogIssues(IEnumerable<ValidationIssue> issues)
    {
        foreach (var issue in issues)
        {
            if (issue.Severity == IssueSeverity.Error)
            {
                _logger.LogError("Configuratie: {Issue}", issue.ToString());
            }
            else
            {
                _logger.LogWarning("Configuratie: {Issue}", issue.ToString());
            }
        }
    }
}
